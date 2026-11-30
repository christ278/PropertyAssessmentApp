using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PropertyAssessmentApp.Data;
using PropertyAssessmentApp.DTOs;
using PropertyAssessmentApp.Helpers;
using PropertyAssessmentApp.Mappers;
using PropertyAssessmentApp.Models;

namespace PropertyAssessmentApp.Controllers.Api;

[ApiController]
[Route("api/patas")]
[AllowAnonymous]
public class PatasExportApiController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<PatasExportApiController> _logger;

    private static readonly PasswordHasher<IntegrationAccount> _passwordHasher = new();
    private static readonly ConcurrentDictionary<string, (int Failures, DateTime LockoutUntil)> _failedAttempts = new();
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions _patasJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public PatasExportApiController(
        ApplicationDbContext context,
        IHttpClientFactory httpClientFactory,
        IConfiguration configuration,
        ILogger<PatasExportApiController> logger)
    {
        _context = context;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _logger = logger;
    }

    public sealed class IntegrationLoginRequest
    {
        public string? Company { get; set; }
        public string Username { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
    }

    /// <summary>
    /// Authenticates an Integration Account (Company, Username, Password) and returns a signed HS256 JWT Bearer access token.
    /// POST: /api/patas/auth/token
    /// </summary>
    [HttpPost("auth/token")]
    public async Task<IActionResult> IssueToken([FromBody] IntegrationLoginRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Username) || string.IsNullOrWhiteSpace(request.Password))
        {
            return Unauthorized(new
            {
                success = false,
                message = "Unauthorized. Invalid integration credentials or inactive account."
            });
        }

        var (account, isLockedOut, authError) = await VerifyIntegrationCredentialsAsync(
            request.Username.Trim(),
            request.Password,
            request.Company);

        if (isLockedOut)
        {
            return StatusCode(429, new
            {
                success = false,
                message = authError ?? "Too many failed authentication attempts. Please try again later."
            });
        }

        if (account == null)
        {
            return Unauthorized(new
            {
                success = false,
                message = authError ?? "Unauthorized. Invalid integration credentials or inactive account."
            });
        }

        var secretKey = _configuration["JwtSettings:SecretKey"];
        const int expiryHours = 12;
        var (token, expiresAt) = JwtHelper.GenerateIntegrationToken(account, secretKey, expiryHours);

        return Ok(new
        {
            success = true,
            message = "Authentication successful.",
            accessToken = token,
            tokenType = "Bearer",
            expiresAt = expiresAt.UtcDateTime,
            expiresInSeconds = expiryHours * 3600,
            company = account.Company,
            username = account.Username
        });
    }

    /// <summary>
    /// Fetches saved TaxDeclaration records from the app, maps them to PATAS TDNDTO format,
    /// applies standard pagination (page + limit/pageSize), filters by kind, and optionally checks
    /// whether each TDN is already saved in PATAS (sets isAlreadyExist).
    /// Requires valid IntegrationAccount credentials (Authorization: Basic or X-Integration-Username / X-Integration-Password).
    /// GET: /api/patas/records?kind=Building&amp;search=...&amp;status=Active&amp;page=1&amp;limit=10&amp;checkPatas=true&amp;onlyNew=false
    /// </summary>
    [HttpGet("records")]
    public async Task<IActionResult> GetRecords(
        [FromQuery] string? kind = null,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        [FromQuery] int page = 1,
        [FromQuery] int? limit = null,
        [FromQuery] int? pageSize = null,
        [FromQuery] bool checkPatas = true,
        [FromQuery] bool onlyNew = false)
    {
        var (authorizedAccount, isLockedOut, authError) = await AuthorizeIntegrationAccountAsync();
        if (isLockedOut)
        {
            return StatusCode(429, new
            {
                success = false,
                message = authError ?? "Too many failed authentication attempts. Try again later."
            });
        }
        if (authorizedAccount == null)
        {
            Response.Headers["WWW-Authenticate"] = "Bearer realm=\"PATAS Integration API\"";
            return Unauthorized(new
            {
                success = false,
                message = authError ?? "Unauthorized. Valid Integration Account credentials are required."
            });
        }

        int requestedLimit = limit ?? pageSize ?? 10;
        int safeLimit = requestedLimit <= 0 ? 10 : Math.Min(requestedLimit, 100);
        int safePage = page < 1 ? 1 : page;

        var query = _context.TaxDeclarations
            .AsNoTracking()
            .Include(t => t.Owner)
            .Include(t => t.LandDetails)
            .Include(t => t.BuildingDetails)
            .Include(t => t.MachineryDetails)
            .AsQueryable();

        // Filter by PropertyKind (Land, Building, Machinery or 1, 2, 3)
        if (!string.IsNullOrWhiteSpace(kind) && !kind.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParsePropertyKindFilter(kind, out var parsedKind))
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"Invalid kind '{kind}'. Allowed values: Land, Building, Machinery, All.",
                    page = safePage,
                    limit = safeLimit,
                    totalCount = 0,
                    totalPages = 1,
                    data = new List<TDNDTO>()
                });
            }

            query = query.Where(t => t.Kind == parsedKind);
        }

        // Optional status filter (Active, Pending, Cancelled, etc.)
        if (!string.IsNullOrWhiteSpace(status) && !status.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            if (Enum.TryParse<AssessmentStatus>(status.Trim(), true, out var parsedStatus))
            {
                query = query.Where(t => t.Status == parsedStatus);
            }
        }

        // Optional search keyword (TDN, PIN, OwnerName, LotNo)
        if (!string.IsNullOrWhiteSpace(search))
        {
            var kw = search.Trim();
            query = query.Where(t =>
                t.TaxDeclarationNumber.Contains(kw) ||
                t.PropertyIndexNumber.Contains(kw) ||
                t.OwnerName.Contains(kw) ||
                t.LotNo.Contains(kw));
        }

        int totalCount = await query.CountAsync();
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safeLimit));
        if (safePage > totalPages) safePage = totalPages;

        var entities = await query
            .OrderBy(t => t.TaxDeclarationNumber)
            .Skip((safePage - 1) * safeLimit)
            .Take(safeLimit)
            .ToListAsync();

        var mapped = entities.Select(DataTransferMapper.MapToPatasDto).ToList();

        bool patasChecked = false;
        if ((checkPatas || onlyNew) && mapped.Count > 0)
        {
            patasChecked = await PopulatePatasExistenceAsync(mapped);
            if (onlyNew)
            {
                mapped = mapped.Where(d => !d.isAlreadyExist).ToList();
            }
        }

        return Ok(new
        {
            success = true,
            message = $"Fetched {mapped.Count} record(s) mapped to PATAS TDNDTO.",
            authorizedCompany = authorizedAccount.Company,
            page = safePage,
            limit = safeLimit,
            pageSize = safeLimit,
            totalCount,
            totalPages,
            patasChecked,
            data = mapped
        });
    }

    /// <summary>
    /// Fetches all Property Assessment and Inspection transactions that do not have an OR Number yet.
    /// Protected by IntegrationAccount authorization.
    /// GET: /api/patas/transactions/no-or?module=All&amp;kind=All&amp;search=...&amp;page=1&amp;limit=10
    /// </summary>
    [HttpGet("transactions/no-or")]
    public async Task<IActionResult> GetTransactionsWithoutOr(
        [FromQuery] string? module = null,
        [FromQuery] string? kind = null,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int? limit = null,
        [FromQuery] int? pageSize = null)
    {
        var (authorizedAccount, isLockedOut, authError) = await AuthorizeIntegrationAccountAsync();
        if (isLockedOut)
        {
            return StatusCode(429, new
            {
                success = false,
                message = authError ?? "Too many failed authentication attempts. Try again later."
            });
        }
        if (authorizedAccount == null)
        {
            Response.Headers["WWW-Authenticate"] = "Bearer realm=\"PATAS Integration API\"";
            return Unauthorized(new
            {
                success = false,
                message = authError ?? "Unauthorized. Valid Integration Account credentials are required."
            });
        }

        int requestedLimit = limit ?? pageSize ?? 10;
        int safeLimit = requestedLimit <= 0 ? 10 : Math.Min(requestedLimit, 100);
        int safePage = page < 1 ? 1 : page;

        bool includeRpa = string.IsNullOrWhiteSpace(module)
            || module.Equals("All", StringComparison.OrdinalIgnoreCase)
            || module.Equals("PropertyAssessment", StringComparison.OrdinalIgnoreCase)
            || module.Equals("RPA", StringComparison.OrdinalIgnoreCase);

        bool includeRfi = string.IsNullOrWhiteSpace(module)
            || module.Equals("All", StringComparison.OrdinalIgnoreCase)
            || module.Equals("Inspection", StringComparison.OrdinalIgnoreCase)
            || module.Equals("RFI", StringComparison.OrdinalIgnoreCase);

        if (!includeRpa && !includeRfi)
        {
            return BadRequest(new
            {
                success = false,
                message = $"Invalid module '{module}'. Allowed values: PropertyAssessment, Inspection, All."
            });
        }

        string? kindFilter = null;
        if (!string.IsNullOrWhiteSpace(kind) && !kind.Equals("All", StringComparison.OrdinalIgnoreCase))
        {
            if (!TryParsePropertyKindFilter(kind, out var parsedKind))
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"Invalid kind '{kind}'. Allowed values: Land, Building, Machinery, All."
                });
            }
            kindFilter = parsedKind.ToString();
        }

        string? kw = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var combined = new List<UnpaidTransactionItem>();

        if (includeRpa)
        {
            var rpaQuery = _context.PropertyAssessmentRequests
                .AsNoTracking()
                .Where(r => r.ORNumber == null || r.ORNumber.Trim() == "");

            if (kindFilter != null)
            {
                rpaQuery = rpaQuery.Where(r => r.Kind == kindFilter);
            }

            if (kw != null)
            {
                rpaQuery = rpaQuery.Where(r =>
                    r.TrackingNumber.Contains(kw) ||
                    (r.TransactionNo != null && r.TransactionNo.Contains(kw)) ||
                    r.NewOwnerName.Contains(kw) ||
                    (r.PrevTDN != null && r.PrevTDN.Contains(kw)));
            }

            var rpaItems = await rpaQuery
                .Select(r => new UnpaidTransactionItem
                {
                    Id = r.Id,
                    SourceModule = "PropertyAssessment",
                    TrackingNumber = r.TrackingNumber,
                    TransactionNo = r.TransactionNo,
                    TransactionTypeCode = r.TransactionTypeCode,
                    TransactionTypeName = r.TransactionTypeName,
                    Kind = r.Kind,
                    OwnerName = r.NewOwnerName,
                    TaxDeclarationNumber = r.PrevTDN,
                    PropertyIndexNumber = r.PrevPIN,
                    LotNo = r.LotNo,
                    PropertyLocation = r.PropertyLocation,
                    TotalFeesAmount = r.TotalFeesAmount,
                    ORNumber = r.ORNumber,
                    Status = r.Status.ToString(),
                    RequestDate = r.RequestDate,
                    UpdatedDate = r.UpdatedDate
                })
                .ToListAsync();

            combined.AddRange(rpaItems);
        }

        if (includeRfi)
        {
            var rfiQuery = _context.RequestForInspections
                .AsNoTracking()
                .Where(r => r.ORNumber == null || r.ORNumber.Trim() == "");

            if (kindFilter != null)
            {
                rfiQuery = rfiQuery.Where(r => r.Kind == kindFilter);
            }

            if (kw != null)
            {
                rfiQuery = rfiQuery.Where(r =>
                    r.TrackingNumber.Contains(kw) ||
                    (r.TransactionNo != null && r.TransactionNo.Contains(kw)) ||
                    r.OwnerName.Contains(kw) ||
                    r.TaxDeclarationNumber.Contains(kw));
            }

            var rfiItems = await rfiQuery
                .Select(r => new UnpaidTransactionItem
                {
                    Id = r.Id,
                    SourceModule = "Inspection",
                    TrackingNumber = r.TrackingNumber,
                    TransactionNo = r.TransactionNo,
                    TransactionTypeCode = r.TransactionTypeCode,
                    TransactionTypeName = r.TransactionTypeName,
                    Kind = r.Kind,
                    OwnerName = r.OwnerName,
                    TaxDeclarationNumber = r.TaxDeclarationNumber,
                    PropertyIndexNumber = r.PropertyIndexNumber,
                    LotNo = r.LotNo,
                    PropertyLocation = r.PropertyLocation,
                    TotalFeesAmount = r.TotalFeesAmount,
                    ORNumber = r.ORNumber,
                    Status = r.Status.ToString(),
                    RequestDate = r.RequestDate,
                    UpdatedDate = r.UpdatedDate
                })
                .ToListAsync();

            combined.AddRange(rfiItems);
        }

        var ordered = combined
            .OrderByDescending(x => x.RequestDate)
            .ToList();

        int totalCount = ordered.Count;
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safeLimit));
        if (safePage > totalPages) safePage = totalPages;

        var paged = ordered
            .Skip((safePage - 1) * safeLimit)
            .Take(safeLimit)
            .ToList();

        return Ok(new
        {
            success = true,
            message = $"Fetched {paged.Count} transaction(s) without an OR Number.",
            authorizedCompany = authorizedAccount.Company,
            page = safePage,
            limit = safeLimit,
            pageSize = safeLimit,
            totalCount,
            totalPages,
            data = paged
        });
    }

    public sealed class MarkTransactionPaidRequest
    {
        public string TransactionNumber { get; set; } = string.Empty;
        public string ORNumber { get; set; } = string.Empty;
        public DateTime? ORDateIssued { get; set; }
        public string? Module { get; set; }
    }

    /// <summary>
    /// Marks a Property Assessment or Inspection transaction as paid by assigning its Official Receipt (OR) Number.
    /// Protected by IntegrationAccount JWT / credentials.
    /// POST: /api/patas/transactions/mark-paid
    /// </summary>
    [HttpPost("transactions/mark-paid")]
    public async Task<IActionResult> MarkTransactionPaid([FromBody] MarkTransactionPaidRequest request)
    {
        var (authorizedAccount, isLockedOut, authError) = await AuthorizeIntegrationAccountAsync();
        if (isLockedOut)
        {
            return StatusCode(429, new
            {
                success = false,
                message = authError ?? "Too many failed authentication attempts. Try again later."
            });
        }
        if (authorizedAccount == null)
        {
            Response.Headers["WWW-Authenticate"] = "Bearer realm=\"PATAS Integration API\"";
            return Unauthorized(new
            {
                success = false,
                message = authError ?? "Unauthorized. Valid Integration Account credentials are required."
            });
        }

        var txnNo = (request?.TransactionNumber ?? string.Empty).Trim();
        var orNo = (request?.ORNumber ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(txnNo) || string.IsNullOrWhiteSpace(orNo))
        {
            return BadRequest(new
            {
                success = false,
                message = "Both 'transactionNumber' and 'orNumber' are required."
            });
        }

        string? module = request?.Module?.Trim();
        bool checkRpa = string.IsNullOrWhiteSpace(module)
            || module.Equals("All", StringComparison.OrdinalIgnoreCase)
            || module.Equals("PropertyAssessment", StringComparison.OrdinalIgnoreCase)
            || module.Equals("RPA", StringComparison.OrdinalIgnoreCase);

        bool checkRfi = string.IsNullOrWhiteSpace(module)
            || module.Equals("All", StringComparison.OrdinalIgnoreCase)
            || module.Equals("Inspection", StringComparison.OrdinalIgnoreCase)
            || module.Equals("RFI", StringComparison.OrdinalIgnoreCase);

        if (!checkRpa && !checkRfi)
        {
            return BadRequest(new
            {
                success = false,
                message = $"Invalid module '{module}'. Allowed values: PropertyAssessment, Inspection, All."
            });
        }

        var effectiveOrDate = request?.ORDateIssued ?? DateTime.Now;

        if (checkRpa)
        {
            var rpa = await _context.PropertyAssessmentRequests
                .FirstOrDefaultAsync(r => r.TransactionNo == txnNo || r.TrackingNumber == txnNo);

            if (rpa != null)
            {
                rpa.ORNumber = orNo;
                rpa.ORDateIssued = effectiveOrDate;
                rpa.UpdatedDate = DateTime.Now;
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = $"Property Assessment transaction '{txnNo}' marked as paid with O.R. #{orNo}.",
                    authorizedCompany = authorizedAccount.Company,
                    sourceModule = "PropertyAssessment",
                    id = rpa.Id,
                    trackingNumber = rpa.TrackingNumber,
                    transactionNo = rpa.TransactionNo,
                    orNumber = rpa.ORNumber,
                    orDateIssued = rpa.ORDateIssued,
                    status = rpa.Status.ToString()
                });
            }
        }

        if (checkRfi)
        {
            var rfi = await _context.RequestForInspections
                .FirstOrDefaultAsync(r => r.TransactionNo == txnNo || r.TrackingNumber == txnNo);

            if (rfi != null)
            {
                rfi.ORNumber = orNo;
                rfi.ORDateIssued = effectiveOrDate;
                rfi.UpdatedDate = DateTime.Now;
                await _context.SaveChangesAsync();

                return Ok(new
                {
                    success = true,
                    message = $"Inspection transaction '{txnNo}' marked as paid with O.R. #{orNo}.",
                    authorizedCompany = authorizedAccount.Company,
                    sourceModule = "Inspection",
                    id = rfi.Id,
                    trackingNumber = rfi.TrackingNumber,
                    transactionNo = rfi.TransactionNo,
                    orNumber = rfi.ORNumber,
                    orDateIssued = rfi.ORDateIssued,
                    status = rfi.Status.ToString()
                });
            }
        }

        return NotFound(new
        {
            success = false,
            message = $"Transaction '{txnNo}' was not found in Property Assessment or Inspection."
        });
    }

    public sealed class UnpaidTransactionItem
    {
        public Guid Id { get; set; }
        public string SourceModule { get; set; } = string.Empty;
        public string TrackingNumber { get; set; } = string.Empty;
        public string? TransactionNo { get; set; }
        public string TransactionTypeCode { get; set; } = string.Empty;
        public string TransactionTypeName { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string OwnerName { get; set; } = string.Empty;
        public string? TaxDeclarationNumber { get; set; }
        public string? PropertyIndexNumber { get; set; }
        public string? LotNo { get; set; }
        public string? PropertyLocation { get; set; }
        public decimal TotalFeesAmount { get; set; }
        public string? ORNumber { get; set; }
        public string Status { get; set; } = string.Empty;
        public DateTime RequestDate { get; set; }
        public DateTime UpdatedDate { get; set; }
    }

    private async Task<(IntegrationAccount? Account, bool IsLockedOut, string? ErrorMessage)> AuthorizeIntegrationAccountAsync()
    {
        var authHeader = Request.Headers["Authorization"].FirstOrDefault();

        // 1. Preferred: Authorization: Bearer <JWT>
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = authHeader.Substring("Bearer ".Length).Trim();
            var secretKey = _configuration["JwtSettings:SecretKey"];
            if (!JwtHelper.ValidateIntegrationToken(token, out var jwtPayload, out _, secretKey) || jwtPayload == null)
            {
                return (null, false, "Unauthorized. Invalid or expired JWT token.");
            }

            if (!Guid.TryParse(jwtPayload.AccountId, out var accountId))
            {
                return (null, false, "Unauthorized. Invalid or expired JWT token.");
            }

            var tokenAccount = await _context.IntegrationAccounts.FirstOrDefaultAsync(a => a.Id == accountId);
            if (tokenAccount == null || !tokenAccount.IsActive)
            {
                return (null, false, "Unauthorized. Integration account is inactive or no longer exists.");
            }

            try
            {
                tokenAccount.LastUsedAt = DateTime.Now;
                await _context.SaveChangesAsync();
            }
            catch
            {
                // Non-fatal
            }

            return (tokenAccount, false, null);
        }

        // 2. Fallback: Basic Auth or X-Integration-Username / X-Integration-Password headers
        string? username = null;
        string? password = null;
        string? company = Request.Headers["X-Company"].FirstOrDefault()
                       ?? Request.Headers["X-Integration-Company"].FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var encoded = authHeader.Substring("Basic ".Length).Trim();
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                var sepIndex = decoded.IndexOf(':');
                if (sepIndex > 0)
                {
                    username = decoded.Substring(0, sepIndex).Trim();
                    password = decoded.Substring(sepIndex + 1);
                }
            }
            catch
            {
                return (null, false, "Unauthorized. Invalid integration credentials or inactive account.");
            }
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            username = Request.Headers["X-Integration-Username"].FirstOrDefault()?.Trim();
            password = Request.Headers["X-Integration-Password"].FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            return (null, false, "Unauthorized. Provide a Bearer JWT from POST /api/patas/auth/token (or Basic / X-Integration-Username & X-Integration-Password headers).");
        }

        return await VerifyIntegrationCredentialsAsync(username, password, company);
    }

    private async Task<(IntegrationAccount? Account, bool IsLockedOut, string? ErrorMessage)> VerifyIntegrationCredentialsAsync(
        string username,
        string password,
        string? company)
    {
        var clientIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var rateKey = $"{clientIp}:{username.ToUpperInvariant()}";

        if (_failedAttempts.TryGetValue(rateKey, out var state))
        {
            if (state.Failures >= MaxFailedAttempts && state.LockoutUntil > DateTime.UtcNow)
            {
                return (null, true, "Too many failed authentication attempts. Please try again in 5 minutes.");
            }
            if (state.LockoutUntil <= DateTime.UtcNow)
            {
                _failedAttempts.TryRemove(rateKey, out _);
            }
        }

        const string genericAuthError = "Unauthorized. Invalid integration credentials or inactive account.";

        var account = await _context.IntegrationAccounts
            .FirstOrDefaultAsync(a => a.Username == username);

        bool companyMatches = account != null &&
            (string.IsNullOrWhiteSpace(company) ||
             string.Equals(account.Company.Trim(), company.Trim(), StringComparison.OrdinalIgnoreCase));

        var verifyResult = (account != null && account.IsActive && companyMatches)
            ? _passwordHasher.VerifyHashedPassword(account, account.PasswordHash, password)
            : PasswordVerificationResult.Failed;

        if (account == null || !account.IsActive || !companyMatches || verifyResult == PasswordVerificationResult.Failed)
        {
            _failedAttempts.AddOrUpdate(
                rateKey,
                _ => (1, DateTime.UtcNow.Add(LockoutDuration)),
                (_, prev) =>
                {
                    var nextCount = prev.Failures + 1;
                    return (nextCount, DateTime.UtcNow.Add(LockoutDuration));
                });

            _logger.LogWarning("Failed PATAS API auth attempt from {Ip} for username '{Username}'", clientIp, username);
            return (null, false, genericAuthError);
        }

        _failedAttempts.TryRemove(rateKey, out _);

        try
        {
            if (verifyResult == PasswordVerificationResult.SuccessRehashNeeded)
            {
                account.PasswordHash = _passwordHasher.HashPassword(account, password);
            }
            account.LastUsedAt = DateTime.Now;
            await _context.SaveChangesAsync();
        }
        catch
        {
            // Non-fatal if LastUsedAt/rehash update fails
        }

        return (account, false, null);
    }

    private async Task<bool> PopulatePatasExistenceAsync(List<TDNDTO> items)
    {
        var baseUrl = _configuration["PatasSettings:BaseUrl"] ?? _configuration["PatasBaseUrl"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _logger.LogWarning("PatasSettings:BaseUrl is missing; skipping live PATAS existence check.");
            return false;
        }

        var apiKeyHeader = _configuration["PatasSettings:ApiKeyHeader"] ?? _configuration["PatasApiKeyHeader"] ?? "X-Api-Key";
        var apiKeyValue = _configuration["PatasSettings:ApiKeyValue"] ?? _configuration["PatasApiKeyValue"] ?? string.Empty;

        var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(5);

        using var throttle = new SemaphoreSlim(5);
        var tasks = items.Select(async item =>
        {
            var tdn = (item.TDN ?? item.TDN1 ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(tdn)) return;

            await throttle.WaitAsync();
            try
            {
                var separator = baseUrl.Contains('?') ? "&" : "?";
                var url = $"{baseUrl}{separator}filter=TDN&keyword={Uri.EscapeDataString(tdn)}&pagenumber=1&pagesize=1";
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(apiKeyHeader) && !string.IsNullOrWhiteSpace(apiKeyValue))
                {
                    req.Headers.TryAddWithoutValidation(apiKeyHeader, apiKeyValue);
                }

                using var resp = await client.SendAsync(req);
                if (!resp.IsSuccessStatusCode) return;

                var json = await resp.Content.ReadAsStringAsync();
                var apiResponse = JsonSerializer.Deserialize<ApiResponseDTO<TDNDTO>>(json, _patasJsonOptions);
                if (apiResponse?.Data != null)
                {
                    item.isAlreadyExist = apiResponse.Data.Any(p =>
                        string.Equals((p.TDN ?? p.TDN1 ?? string.Empty).Trim(), tdn, StringComparison.OrdinalIgnoreCase));
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "PATAS check failed for TDN {Tdn}", tdn);
            }
            finally
            {
                throttle.Release();
            }
        });

        await Task.WhenAll(tasks);
        return true;
    }

    private static bool TryParsePropertyKindFilter(string rawKind, out PropertyKind kind)
    {
        var clean = rawKind.Trim();
        if (Enum.TryParse<PropertyKind>(clean, true, out kind) && Enum.IsDefined(typeof(PropertyKind), kind))
        {
            return true;
        }

        if (clean.StartsWith("Land", StringComparison.OrdinalIgnoreCase))
        {
            kind = PropertyKind.Land;
            return true;
        }
        if (clean.StartsWith("Build", StringComparison.OrdinalIgnoreCase) || clean.Equals("Bldg", StringComparison.OrdinalIgnoreCase))
        {
            kind = PropertyKind.Building;
            return true;
        }
        if (clean.StartsWith("Mach", StringComparison.OrdinalIgnoreCase))
        {
            kind = PropertyKind.Machinery;
            return true;
        }

        kind = default;
        return false;
    }
}

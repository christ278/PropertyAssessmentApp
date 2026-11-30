using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PropertyAssessmentApp.Data;
using PropertyAssessmentApp.Models;

namespace PropertyAssessmentApp.Controllers;

[Authorize(Roles = "SystemAdmin,CityAssessor")]
public class IntegrationAccountController : Controller
{
    private readonly ApplicationDbContext _context;
    private static readonly PasswordHasher<IntegrationAccount> _passwordHasher = new();

    public IntegrationAccountController(ApplicationDbContext context)
    {
        _context = context;
    }

    // GET: /IntegrationAccount
    public async Task<IActionResult> Index(string? search = null, int page = 1, int limit = 10)
    {
        int safeLimit = limit <= 0 ? 10 : Math.Min(limit, 100);
        int safePage = page < 1 ? 1 : page;

        var query = _context.IntegrationAccounts.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var kw = search.Trim();
            query = query.Where(a => a.Company.Contains(kw) || a.Username.Contains(kw));
        }

        int totalCount = await query.CountAsync();
        int totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)safeLimit));
        if (safePage > totalPages) safePage = totalPages;

        var items = await query
            .OrderByDescending(a => a.CreatedAt)
            .Skip((safePage - 1) * safeLimit)
            .Take(safeLimit)
            .ToListAsync();

        ViewBag.Search = search;
        ViewBag.Page = safePage;
        ViewBag.Limit = safeLimit;
        ViewBag.TotalCount = totalCount;
        ViewBag.TotalPages = totalPages;

        return View(items);
    }

    // POST: /IntegrationAccount/Save
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Save(Guid? id, string company, string username, string? password, bool isActive = true)
    {
        company = (company ?? string.Empty).Trim();
        username = (username ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(company) || string.IsNullOrWhiteSpace(username))
        {
            TempData["ErrorMessage"] = "Company and Username are required.";
            return RedirectToAction(nameof(Index));
        }

        bool duplicateUsername = await _context.IntegrationAccounts
            .AnyAsync(a => a.Username == username && (!id.HasValue || a.Id != id.Value));

        if (duplicateUsername)
        {
            TempData["ErrorMessage"] = $"Username '{username}' is already registered.";
            return RedirectToAction(nameof(Index));
        }

        if (!id.HasValue || id.Value == Guid.Empty)
        {
            if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
            {
                TempData["ErrorMessage"] = "Password is required and must be at least 8 characters long.";
                return RedirectToAction(nameof(Index));
            }

            var account = new IntegrationAccount
            {
                Id = Guid.NewGuid(),
                Company = company,
                Username = username,
                IsActive = isActive,
                CreatedAt = DateTime.Now
            };
            account.PasswordHash = _passwordHasher.HashPassword(account, password);

            _context.IntegrationAccounts.Add(account);
            await _context.SaveChangesAsync();

            TempData["SuccessMessage"] = $"Integration account for '{company}' created.";
        }
        else
        {
            var existing = await _context.IntegrationAccounts.FindAsync(id.Value);
            if (existing == null)
            {
                TempData["ErrorMessage"] = "Integration account not found.";
                return RedirectToAction(nameof(Index));
            }

            existing.Company = company;
            existing.Username = username;
            existing.IsActive = isActive;

            if (!string.IsNullOrWhiteSpace(password))
            {
                if (password.Length < 8)
                {
                    TempData["ErrorMessage"] = "New password must be at least 8 characters long.";
                    return RedirectToAction(nameof(Index));
                }
                existing.PasswordHash = _passwordHasher.HashPassword(existing, password);
            }

            await _context.SaveChangesAsync();
            TempData["SuccessMessage"] = $"Integration account for '{company}' updated.";
        }

        return RedirectToAction(nameof(Index));
    }

    // POST: /IntegrationAccount/ToggleStatus
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ToggleStatus(Guid id)
    {
        var account = await _context.IntegrationAccounts.FindAsync(id);
        if (account == null)
        {
            TempData["ErrorMessage"] = "Integration account not found.";
            return RedirectToAction(nameof(Index));
        }

        account.IsActive = !account.IsActive;
        await _context.SaveChangesAsync();

        TempData["SuccessMessage"] = $"Account '{account.Username}' ({account.Company}) is now {(account.IsActive ? "Active" : "Inactive")}.";
        return RedirectToAction(nameof(Index));
    }

    // POST: /IntegrationAccount/Delete
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(Guid id)
    {
        var account = await _context.IntegrationAccounts.FindAsync(id);
        if (account == null)
        {
            TempData["ErrorMessage"] = "Integration account not found.";
            return RedirectToAction(nameof(Index));
        }

        _context.IntegrationAccounts.Remove(account);
        await _context.SaveChangesAsync();

        TempData["SuccessMessage"] = $"Integration account '{account.Username}' deleted.";
        return RedirectToAction(nameof(Index));
    }
}

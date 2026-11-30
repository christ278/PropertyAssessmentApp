# PropertyAssessmentApp — PATAS Integration API Documentation

This document describes the authorized REST API endpoints exposed by **PropertyAssessmentApp** for external systems (such as **PATAS** or LGU partner apps) to fetch:

1. **Saved Tax Declarations** mapped to the PATAS `TDNDTO` object format — including filtering for records **not yet saved in PATAS** (`onlyNew=true`).
2. **Unpaid Property Assessment & Inspection Transactions** — all `PropertyAssessmentRequest` and `RequestForInspection` records that do **not** have an Official Receipt (`ORNumber`) yet.

---

## 1. Authentication & Authorization

All endpoints under `/api/patas/*` require an active **Integration Account** registered in the system.

### Creating an Integration Account
1. Log in as **SystemAdministrator** or **CityAssessorHead**.
2. Open **File Maintenance → Integration Accounts** (`/IntegrationAccount`).
3. Click **Add Integration Account** and enter:
   - **Company**: Partner organization / system name (e.g., `PATAS LGU System`)
   - **Username**: Unique API username
   - **Password**: Minimum 8 characters (stored hashed via ASP.NET Core `PasswordHasher`)
   - **Active**: Checked

### Step 1 — Obtain a JWT Access Token (`POST /api/patas/auth/token`)

Log in with the registered **Company**, **Username**, and **Password** to receive a signed HS256 **JWT Bearer token** (valid for 12 hours):

```bash
curl -X POST "https://your-host/api/patas/auth/token" \
  -H "Content-Type: application/json" \
  -d '{
    "company": "PATAS LGU System",
    "username": "patas_sync_user",
    "password": "YourStrongPassword123"
  }'
```

**Sample Token Response (`200 OK`):**
```json
{
  "success": true,
  "message": "Authentication successful.",
  "accessToken": "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9...",
  "tokenType": "Bearer",
  "expiresAt": "2026-12-01T08:46:09Z",
  "expiresInSeconds": 43200,
  "company": "PATAS LGU System",
  "username": "patas_sync_user"
}
```

### Step 2 — Send the JWT Token in API Requests
Include the `accessToken` in the `Authorization` header (always over **HTTPS** in production):

```http
Authorization: Bearer <accessToken>
```

*(Backward-compatible fallback: `Authorization: Basic <base64(username:password)>` or `X-Integration-Username` + `X-Integration-Password` + optional `X-Company` are also supported.)*

### Security & Rate Limiting
- **401 Unauthorized**: Returned when credentials are missing, invalid, company mismatches, or the account is disabled.
- **429 Too Many Requests**: After **5 failed authentication attempts** from the same IP + username, access is temporarily locked for **5 minutes**.

---

## 2. Fetch Saved Records (Mapped to PATAS `TDNDTO`)

```http
GET /api/patas/records
```

Fetches `TaxDeclaration` records saved in **PropertyAssessmentApp**, maps them to the PATAS `TDNDTO` structure, and optionally checks the live PATAS API (`PatasSettings:BaseUrl`) to determine which records are already saved in PATAS.

### How to Fetch Only Records NOT Saved in PATAS
Pass `checkPatas=true` (enabled by default) together with `onlyNew=true`:
- `checkPatas=true` queries your configured PATAS endpoint (`?filter=TDN&keyword={tdn}&pagenumber=1&pagesize=1`) for each record on the current page and sets `isAlreadyExist` (`true` if found in PATAS, `false` if not).
- `onlyNew=true` filters out any record where `isAlreadyExist == true`, returning **only** records saved in PropertyAssessmentApp that are **not yet in PATAS**.

> **Performance Tip:** Always use pagination (`page` + `limit`, e.g. `limit=10` or `limit=25`) when `checkPatas=true` or `onlyNew=true`, because each TDN on the page is checked against PATAS over HTTP (throttled to 5 concurrent requests, 5-second timeout). To export fast without querying PATAS, pass `checkPatas=false`.

### Query Parameters

| Parameter | Type | Default | Description |
|---|---|---|---|
| `kind` | string | `All` | Filter by property kind: `Land`, `Building`, `Machinery`, or `All` (also accepts `1`, `2`, `3`). |
| `status` | string | `All` | Filter by assessment status: `Active`, `Pending`, `Cancelled`, `UnderReassessment`, `PendingAppeal`, or `All`. |
| `search` | string | *(none)* | Keyword search across `TaxDeclarationNumber`, `PropertyIndexNumber`, `OwnerName`, and `LotNo`. |
| `page` | int | `1` | Page number (`>= 1`). |
| `limit` | int | `10` | Records per page (`1` to `100`). Alias: `pageSize`. |
| `checkPatas` | bool | `true` | When `true`, checks PATAS API per TDN on the page and sets `isAlreadyExist`. |
| `onlyNew` | bool | `false` | When `true`, returns only records where `isAlreadyExist == false` (not yet saved in PATAS). |

### Example Requests

**Fetch Building records saved in this app, NOT yet saved in PATAS (paginated):**
```bash
curl -X GET "https://your-host/api/patas/records?kind=Building&page=1&limit=10&checkPatas=true&onlyNew=true" \
  -u "patas_sync_user:YourStrongPassword123" \
  -H "X-Company: PATAS LGU System"
```

**Fetch all Land records (skipping live PATAS check):**
```bash
curl -X GET "https://your-host/api/patas/records?kind=Land&page=1&limit=50&checkPatas=false" \
  -H "X-Integration-Username: patas_sync_user" \
  -H "X-Integration-Password: YourStrongPassword123"
```

### Sample Response (`200 OK`)
```json
{
  "success": true,
  "message": "Fetched 1 record(s) mapped to PATAS TDNDTO.",
  "authorizedCompany": "PATAS LGU System",
  "page": 1,
  "limit": 10,
  "pageSize": 10,
  "totalCount": 42,
  "totalPages": 5,
  "patasChecked": true,
  "data": [
    {
      "tdn": "2026-01-0001-00045",
      "tdN1": "2026-01-0001-00045",
      "pin": "187-00-0001-021-017-1001",
      "arpNo": "187-00-0001-021-017-1001",
      "kind": "Building",
      "propertyTypeId": 2,
      "displayName": "DELA CRUZ, JUAN M.",
      "ownerAddress": "BRGY. ZONE I, KORONADAL CITY",
      "ownerTIN": "123-456-789-000",
      "classification": "Residential",
      "classificationId": 1,
      "totalArea": 120.00,
      "unit": "sq.m.",
      "totalMarketValue": 1710000.00,
      "totalAssessedValue": 684000.00,
      "assessmentLevelPercent": 40.00,
      "yearEffectivity": 2026,
      "quarterEffectivity": 1,
      "taxability": true,
      "isApproved": true,
      "isCancelled": false,
      "isAlreadyExist": false
    }
  ]
}
```

---

## 3. Fetch Unpaid Property Assessment & Inspection Transactions (No OR Number)

```http
GET /api/patas/transactions/no-or
```

Fetches all **Property Assessment** (`PropertyAssessmentRequests`) and **Inspection** (`RequestForInspections`) transactions that do **not** have an Official Receipt Number (`ORNumber` is `null` or empty), sorted newest first by `RequestDate`.

### Query Parameters

| Parameter | Type | Default | Description |
|---|---|---|---|
| `module` | string | `All` | Filter by source module: `PropertyAssessment` (or `RPA`), `Inspection` (or `RFI`), or `All`. |
| `kind` | string | `All` | Filter by property kind: `Land`, `Building`, `Machinery`, or `All`. |
| `search` | string | *(none)* | Keyword search across `TrackingNumber`, `TransactionNo`, `OwnerName`, and `TaxDeclarationNumber` / `PrevTDN`. |
| `page` | int | `1` | Page number (`>= 1`). |
| `limit` | int | `10` | Records per page (`1` to `100`). Alias: `pageSize`. |

### Example Requests

**Fetch all unpaid Property Assessment & Inspection transactions:**
```bash
curl -X GET "https://your-host/api/patas/transactions/no-or?page=1&limit=10" \
  -u "patas_sync_user:YourStrongPassword123"
```

**Fetch only unpaid Inspection transactions for Building:**
```bash
curl -X GET "https://your-host/api/patas/transactions/no-or?module=Inspection&kind=Building&page=1&limit=25" \
  -H "X-Integration-Username: patas_sync_user" \
  -H "X-Integration-Password: YourStrongPassword123"
```

### Sample Response (`200 OK`)
```json
{
  "success": true,
  "message": "Fetched 2 transaction(s) without an OR Number.",
  "authorizedCompany": "PATAS LGU System",
  "page": 1,
  "limit": 10,
  "pageSize": 10,
  "totalCount": 2,
  "totalPages": 1,
  "data": [
    {
      "id": "b7f9c120-1234-4abc-9def-0123456789ab",
      "sourceModule": "PropertyAssessment",
      "trackingNumber": "RPA-2026-00018",
      "transactionNo": "TXN-2026-0018",
      "transactionTypeCode": "SD",
      "transactionTypeName": "Subdivision",
      "kind": "Land",
      "ownerName": "DELA CRUZ, JUAN M.",
      "taxDeclarationNumber": "11-0001-02553",
      "propertyIndexNumber": "187-00-0001-021-017",
      "lotNo": "Lot 21-B",
      "propertyLocation": "BRGY. ZONE I",
      "totalFeesAmount": 350.00,
      "orNumber": null,
      "status": "Receiving",
      "requestDate": "2026-11-30T09:15:00",
      "updatedDate": "2026-11-30T09:15:00"
    },
    {
      "id": "c4a2e890-5678-4def-8abc-9876543210fe",
      "sourceModule": "Inspection",
      "trackingNumber": "RFI-2026-00009",
      "transactionNo": "INSP-2026-0009",
      "transactionTypeCode": "DC",
      "transactionTypeName": "Discovery/New Declaration",
      "kind": "Building",
      "ownerName": "SANTOS, MARIA L.",
      "taxDeclarationNumber": "2026-01-0002-00000",
      "propertyIndexNumber": "187-00-0002-005-001-1001",
      "lotNo": "Lot 5",
      "propertyLocation": "BRGY. MORALES",
      "totalFeesAmount": 200.00,
      "orNumber": null,
      "status": "Receiving",
      "requestDate": "2026-11-29T14:20:00",
      "updatedDate": "2026-11-29T14:20:00"
    }
  ]
}
```

---

## 4. Mark Transaction as Paid & Assign OR Number

```http
POST /api/patas/transactions/mark-paid
```

Marks a **Property Assessment** or **Inspection** transaction as paid by saving its Official Receipt (`ORNumber`) and `ORDateIssued`. Once marked paid, the transaction will no longer appear in `GET /api/patas/transactions/no-or`.

### Request Body (`application/json`)

| Field | Type | Required | Description |
|---|---|---|---|
| `transactionNumber` | string | Yes | The `TransactionNo` or `TrackingNumber` of the transaction (e.g., `TX-20261130-841`). |
| `orNumber` | string | Yes | Official Receipt (O.R.) Number issued for the payment. |
| `orDateIssued` | datetime | No | Date the O.R. was issued (defaults to current server timestamp if omitted). |
| `module` | string | No | Optional module hint: `PropertyAssessment`, `Inspection`, or `All` (default `All`). |

### Example Request
```bash
curl -X POST "https://your-host/api/patas/transactions/mark-paid" \
  -H "Authorization: Bearer <accessToken>" \
  -H "Content-Type: application/json" \
  -d '{
    "transactionNumber": "TX-20261130-841",
    "orNumber": "OR-2026-00123"
  }'
```

### Sample Response (`200 OK`)
```json
{
  "success": true,
  "message": "Property Assessment transaction 'TX-20261130-841' marked as paid with O.R. #OR-2026-00123.",
  "authorizedCompany": "PATAS LGU System",
  "sourceModule": "PropertyAssessment",
  "id": "2170b9f2-bc5a-43be-8d81-5e3e68bd2e86",
  "trackingNumber": "TX-20261130-841",
  "transactionNo": "TX-20261130-841",
  "orNumber": "OR-2026-00123",
  "orDateIssued": "2026-11-30T21:07:00",
  "status": "Receiving"
}
```

---

## 5. Common HTTP Status Codes

| Status | Meaning |
|---|---|
| `200 OK` | Request succeeded; JSON payload returned in `data`. |
| `400 Bad Request` | Invalid `kind` or `module` query parameter. |
| `401 Unauthorized` | Missing, invalid, or disabled Integration Account credentials (or `X-Company` mismatch). |
| `429 Too Many Requests` | Temporarily locked out after 5 consecutive failed auth attempts (wait 5 minutes). |

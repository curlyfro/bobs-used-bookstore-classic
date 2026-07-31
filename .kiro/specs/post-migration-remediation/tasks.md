# Implementation Plan

## Overview

Tasks are dependency-ordered per the design's sequencing section: configuration first (auth and file services read through it), then the data layer, then the web layer, then cleanup, tests, and infrastructure review.

Every task ends with `dotnet build BobsBookstoreClassic.sln` meeting the verified baseline of **0 errors and 0 warnings**. A new warning is a regression (Property 11).

**Baseline caveat, discovered during execution.** The Debug 0/0 baseline holds only for incremental builds. A clean build reveals pre-existing warnings that are normally hidden by up-to-date checks:

| Project | Clean-build warnings | Owner |
|---|---|---|
| `Bookstore.Cdk` | 3 × `CS0612`/`CS0618`, obsolete `CloudFrontWebDistribution` in `CoreStack.cs` (~lines 110, 115) | Task 18 |
| `Bookstore.Domain` | 63 × `CS8618`/`CS8625`/`CS8603`, nullable reference types enabled without annotating entities | Task 22 |

Both predate this spec. Do not treat them as regressions and do not chase them from an unrelated task. The `Bookstore.Domain` warnings are not cosmetic — they share a root cause with the seed-validation blocker in task 22.

Tasks 1–17 and 19–20 are local and reversible. Task 18 is read-only. Nothing in this plan deploys infrastructure.

## Task Dependency Graph

```mermaid
graph TD
    T1[1. Config diagnostics] --> T2[2. Converge key space]
    T2 --> T3[3. Delete empty appsettings]
    T4[4. Wire seed] --> T6[6. Generate migration]
    T5[5. Design-time factory] --> T6
    T2 --> T5
    T6 --> T7[7. Apply migration]
    T6 --> T20[20. Document workflow]
    T8[8. Fix captive dependency] --> T9[9. Fix pipeline order]
    T9 --> T10[10. Authorization audit]
    T11[11. Forwarded headers]
    T12[12. Remove dead code]
    T13[13. Test project] --> T14[14. Config tests]
    T13 --> T15[15. Seed tests]
    T13 --> T16[16. Middleware tests]
    T13 --> T17[17. Eager-loading tests]
    T2 --> T14
    T4 --> T15
    T8 --> T16
    T6 --> T17
    T18[18. CDK template diff]
    T19[19. Secrets posture]
```

Wave definitions for parallel scheduling. Tasks within a wave have no dependency on each other and can run concurrently.

```json
{
  "waves": [
    {
      "wave": 1,
      "tasks": ["1", "4", "8", "11", "12", "13", "18", "19"],
      "rationale": "Independent roots. Config diagnostics, seed wiring, middleware fix, forwarded headers, dead code removal, test project scaffold, CDK diff, and secrets audit touch disjoint files."
    },
    {
      "wave": 2,
      "tasks": ["2", "9", "15", "16"],
      "rationale": "Key-space convergence follows the diagnostics it reports through. Pipeline order follows the captive-dependency fix in the same file. Seed and middleware tests need the test project plus their subjects."
    },
    {
      "wave": 3,
      "tasks": ["3", "5", "10", "14"],
      "rationale": "Deleting the empty appsettings and adding the design-time factory both depend on the settled configuration contract. The authorization audit follows the corrected pipeline. Config tests need the converged key space."
    },
    {
      "wave": 4,
      "tasks": ["6"],
      "rationale": "Migration generation needs both the wired seed and the design-time factory."
    },
    {
      "wave": 5,
      "tasks": ["7", "17", "20"],
      "rationale": "Applying the migration, eager-loading tests against the resulting schema, and documenting the workflow all follow migration generation."
    }
  ]
}
```

## Tasks

- [x] 1. Make configuration failures diagnosable
  - Add `ConfigurationKeyNotFoundException` to `Bookstore.Data`, taking the missing key and the available key collection
  - Message names the missing key and lists sibling keys sharing its prefix; it must never include a configuration value, since these carry connection strings and client IDs
  - Change `BookstoreConfiguration.GetSetting`, `GetSetting<T>`, and `GetConnectionString` from raw dictionary indexers to `TryGetValue` plus this exception
  - Keep the throwing contract rather than returning null: callers such as `S3FileService` pass results straight into AWS requests
  - _Requirements: 2.1, 2.3, 10.4_

- [x] 2. Converge the configuration key space
  - In the `BookstoreConfiguration` constructor, flatten the whole `IConfiguration` tree into the slash-delimited key space, mapping `:` to `/` so `Authentication:Cognito:LocalClientId` resolves as `Authentication/Cognito/LocalClientId`
  - This is the key space `LoadAwsSsmParameters` already produces after stripping the `/BobsBookstore/` root, so JSON and SSM converge and no call site changes
  - Retain the existing `AppSettings` section read for backward compatibility, and preserve environment-variable precedence over JSON
  - Verify `Services:FileService` set to `aws` in an otherwise local run no longer throws on `GetSetting("Files/BucketName")`
  - _Requirements: 2.1, 2.2, 2.6, 3.7_

- [ ] 3. Delete the empty `Bookstore.Data/appsettings.json`
  - The file contains only `{}`; the design-time factory reads from the startup project instead, keeping one source of truth for the connection string
  - Confirm no csproj `Content`/`None` item or code path references it before deleting
  - _Requirements: 2.5_

- [x] 4. Wire the orphaned seed into the model
  - Append `BookstoreDbInitializer.Seed(modelBuilder);` as the last statement of `ApplicationDbContext.OnModelCreating`, after existing entity configuration so relationships are established before seed rows attach
  - Do not rewrite the seed data. It already exists and is correct: 24 `ReferenceDataItem` rows and 8 `Book` rows via `HasData`
  - Confirm each seeded `Book` foreign key lands in its correct reference band — `publisherId` 15–24, `bookTypeId` 1–3, `genreId` 8–14, `conditionId` 4–7
  - _Requirements: 1.1_

- [ ] 5. Add the design-time DbContext factory
  - Add `Microsoft.EntityFrameworkCore.Design` 10.0.10 to `Bookstore.Data.csproj` with `PrivateAssets="all"` so it does not flow to consumers
  - Create `Bookstore.Data/DesignTimeDbContextFactory.cs` implementing `IDesignTimeDbContextFactory<ApplicationDbContext>`
  - Read the connection string from key `BookstoreDatabaseConnection` — **not** `DefaultConnection`, which does not exist in this codebase
  - Load `appsettings.json` as `optional: true` plus environment variables, and throw an explicit message naming the key and the `--startup-project` fix when it is absent, rather than surfacing a `FileNotFoundException`
  - Verify with `dotnet ef dbcontext info --project app/Bookstore.Data --startup-project app/Bookstore.Web`
  - _Requirements: 1.2, 1.3_

- [ ] 22. Align domain entity nullability with intended optionality (BLOCKER — must precede task 6)
  - Discovered by task 15. `Bookstore.Domain` sets `<Nullable>enable</Nullable>`, so EF treats every non-nullable reference-type property as **required**. `Book.Summary` is declared `string` but all 8 seeded books pass `summary: null`, so `ModelValidator` throws `The seed entity for entity type 'Book' cannot be added because no value was provided for the required property 'Summary'`
  - This fails **every** `DbContext` model build, not just tests, and would fail `dotnet ef migrations add`. Confirmed not provider-specific — reproduces on SQL Server and SQLite
  - Minimum fix: annotate `Book.Summary` as `string?`. This matches the constructor's own `string summary = null` optional parameter and the legacy EF6 schema, where an unannotated reference type was nullable by default
  - Then audit the other domain entities for the same mismatch. This is a **schema-fidelity** issue, not just a warning cleanup: an unannotated reference-type property generates a `NOT NULL` column where the legacy schema allowed null, which would silently diverge the migration from the database it replaces
  - Constrain the audit to properties with positive evidence of optionality — an optional constructor parameter defaulting to null, a seeded null, or known-nullable legacy semantics. Report anything ambiguous rather than guessing; do not blanket-annotate to silence the 63 warnings
  - Do not change `Customer.Sub`, which has explicit `HasMaxLength(450)` and a unique index and must stay required
  - _Requirements: 1.1, 1.4, 5.2_

- [ ] 6. Generate and review the initial migration
  - Run `dotnet ef migrations add InitialCreate --project app/Bookstore.Data --startup-project app/Bookstore.Web`
  - Review the generated migration for all 8 `DbSet` entities, the `ReferenceDataItem` → `ReferenceData` table mapping, the composite `ShoppingCartItem` key on `(Id, ShoppingCartId)` with `ValueGeneratedOnAdd` on `Id`, the unique index on `Customer.Sub` typed `nvarchar(450)`, `Restrict` delete behavior on all `Book`/`Offer`/`Order` foreign keys, and 32 `InsertData` rows
  - Confirm `dotnet ef migrations has-pending-model-changes` reports none, proving the migration is a complete projection of the model
  - Do **not** add `Database.MigrateAsync()` to startup. Concurrent ECS task starts make startup migration a known failure mode; migration belongs in the deployment pipeline
  - _Requirements: 1.4, 1.6_

- [ ] 7. Apply the migration to a local database
  - Run `dotnet ef database update --project app/Bookstore.Data --startup-project app/Bookstore.Web` against the LocalDB instance in the committed connection string
  - Confirm exactly 24 reference-data rows and 8 book rows at their declared IDs, and that re-applying does not duplicate them
  - Requires SQL Server LocalDB. If unavailable, report that rather than substituting a different provider, since provider differences would invalidate the check
  - _Requirements: 1.5_

- [x] 8. Fix the captive dependency in `LocalAuthenticationMiddleware`
  - Remove `ICustomerService` from the constructor and accept it as a second parameter on `Invoke(HttpContext, ICustomerService)`
  - Middleware is instantiated once per application, so constructor-injecting this scoped service captures a `DbContext` for the process lifetime and shares it across concurrent requests — a fault that appears under load, not in single-request testing
  - Keep the existing branching, claims, and cookie behavior unchanged
  - _Requirements: 3.3, 7.5_

- [x] 9. Fix the authentication pipeline order
  - Move the `app.UseMiddleware<LocalAuthenticationMiddleware>()` registration from after `UseAuthorization()` to before `UseAuthentication()`
  - It currently works only incidentally, because the global `AuthorizeFilter` is an MVC filter that runs during endpoint execution. It breaks as soon as any endpoint carries `[Authorize]` metadata, which `UseAuthorization` evaluates directly
  - Confirm local mode still signs in via `/Authentication/Login` and reaches protected routes
  - _Requirements: 3.3, 3.5_

- [ ] 10. Audit the authorization surface
  - The global `AuthorizeFilter` makes authentication the default. Already verified anonymous: `HomeController`, `SearchController`, `ShoppingCartController`, `WishlistController`, Admin `ErrorController`
  - Confirm `AuthenticationController` is anonymous. This is the highest-risk item: if the sign-in entry point requires authentication, sign-in cannot complete and the app is unusable
  - Confirm `AddressController`, `CheckoutController`, `OrdersController`, and `ResaleController` are intended to require authentication
  - **Verify `AdminAreaControllerBase` enforces the `Administrators` role.** The global filter checks identity only, so without an explicit role requirement the admin area is reachable by any signed-in customer. Report findings before changing authorization behavior
  - _Requirements: 3.4, 3.6_

- [x] 11. Configure forwarded headers
  - Add `ForwardedHeadersOptions` for `XForwardedFor` and `XForwardedProto`, and call `UseForwardedHeaders()` as the **first** middleware, before `UseHttpsRedirection`
  - Clearing `KnownNetworks`/`KnownProxies` is required because the ALB address is not known ahead of time; add a code comment recording that this is safe only because the container is not directly internet-reachable, so the pattern is not copied into a different topology
  - Verify a request carrying `X-Forwarded-Proto: https` produces no redirect
  - _Requirements: 5.6_

- [x] 12. Remove dead code left by the migration
  - Remove `using System.Drawing;` and other unused imports from `Bookstore.Web/Helpers/HttpContextExtensions.cs`. The only method uses cookies and `Guid`; both projects enable `ImplicitUsings`, so most explicit imports there are redundant
  - Add no imaging package. The clean build confirms `System.Drawing` binds to the cross-platform `System.Drawing.Primitives` in the shared framework, and the Windows-only `System.Drawing.Common` is not referenced, so there is no Linux risk
  - Delete `Helpers/IOwinRequestExtensions.cs` (OWIN is gone) and `Areas/Admin/AdminAreaRegistration.cs` (MVC5 area registration)
  - Delete `Web.config`, `Web.Debug.config`, and `Web.Release.config`. `dotnet publish` generates its own `web.config` for the ASP.NET Core Module; the committed copies are stale
  - Grep for references and build after each deletion to confirm nothing depended on it
  - _Requirements: 5.1, 5.2, 5.3, 5.4_

- [x] 13. Create the test project
  - Add `app/Bookstore.Tests` (xUnit) referencing `Bookstore.Data`, `Bookstore.Domain`, and `Bookstore.Web`, and register it in `BobsBookstoreClassic.sln`
  - Add `Microsoft.EntityFrameworkCore.Sqlite` for data tests. Do not use the EF in-memory provider: it ignores the composite key, unique index, and `Restrict` delete behavior this migration is meant to encode
  - Confirm `dotnet test BobsBookstoreClassic.sln` executes and reports results instead of finding no tests
  - _Requirements: 8.1, 8.2_

- [ ] 14. Test the configuration contract
  - Cover resolution via the flattened slash key space and via the legacy `AppSettings` section
  - Cover environment-variable precedence over JSON, and that a later `AddSetting` wins over both
  - Cover that a missing key throws `ConfigurationKeyNotFoundException` naming the key, and assert the message contains no configuration values
  - _Requirements: 8.3, 2.3, 2.6_

- [ ] 15. Test the seed wiring
  - Assert against model metadata that 24 `ReferenceDataItem` and 8 `Book` seed entries are present with expected IDs, keeping the test fast and provider-independent
  - Assert every seeded book foreign key resolves to a seeded reference row of the matching `ReferenceDataType`
  - _Requirements: 8.4, 1.1_

- [ ] 16. Test the local authentication middleware
  - Assert `Invoke` builds the expected principal with name, nameidentifier, given_name, family_name, and `Administrators` role claims
  - Assert `ICustomerService` is resolved per invocation rather than captured, covering the fix from task 8
  - _Requirements: 8.3, 3.3_

- [ ] 17. Test repository eager loading
  - Cover repository queries against SQLite, asserting navigation properties are populated so EF Core's opt-in lazy loading surfaces as a test failure rather than a null at runtime
  - Add explicit `Include` calls where a required navigation property comes back null, and cover `PaginatedList<>` counts and page boundaries
  - _Requirements: 7.5, 7.6, 8.5_

- [ ] 18. Review infrastructure template changes
  - Run `cdk synth` and confirm it completes on net10.0
  - Establish a pre-transformation baseline by synthesizing from the last pre-migration commit if none exists. Diffing against nothing is not a check
  - Diff each synthesized template against that baseline and explain every difference
  - Review cdk-nag v3 notes for renamed rule packs, changed suppression APIs, and `NagPack` constructor changes; update `GlobalSuppressions.cs` and stack suppressions as needed, and triage any new finding
  - Read-only. **`cdk deploy` against any shared or production environment is out of scope and requires explicit operator approval**
  - _Requirements: 9.1, 9.2, 9.3, 9.4, 9.5_

- [ ] 19. Confirm the secrets posture
  - Record that the transformation report's critical finding against `DbSecrets.cs` is a false positive: it is a POCO with six auto-properties and no literal values. Keep it free of literal credentials
  - Confirm the committed connection string stays a LocalDB value using integrated security with no password, and that placeholder values remain in the checked-in `appsettings.json`
  - Verify `.gitignore` excludes environment-specific override files such as `appsettings.*.local.json` and user secrets
  - Document that non-development connection strings come from `ConnectionStrings__BookstoreDatabaseConnection`, SSM, or Secrets Manager
  - _Requirements: 10.1, 10.2, 10.4, 10.5_

- [ ] 20. Document the migration workflow
  - Record in the README that schema changes require `dotnet ef database update` as a deployment step, since the legacy auto-create and auto-seed behavior is gone and startup migration was deliberately rejected
  - Note the `--startup-project app/Bookstore.Web` requirement for all EF tooling commands
  - **Fix stale README instructions found during task 12:** `README.md` line ~21 tells the reader to change the `Services/` app setting in `web.config`'s `<appSettings>`. That file no longer exists and settings now live in `appsettings.json` under `Services:*`. Update to match reality
  - _Requirements: 1.6_

- [ ] 21. Retire the dead `config-scripts/Update-ConnectionString.ps1`
  - Discovered during task 12. The script reads and rewrites `app/Bookstore.Web/Web.config`, which task 12 deleted, so it now throws on `Get-Content`
  - It was already dead before that deletion: the app reads `ConnectionStrings__BookstoreDatabaseConnection` or SSM, never a `Web.config` connection string, and the CDK ECS stack builds via `ContainerImage.FromAsset` with no PowerShell step
  - Confirm nothing invokes it — a repo-wide grep for `config-scripts` and `Update-ConnectionString` returned only the script itself — then delete it, and the `config-scripts` folder if it holds nothing else live
  - Note that the script fetches RDS credentials from Secrets Manager and writes a password into a config file on disk. That pattern must not be reintroduced; document the SSM/environment-variable approach instead
  - _Requirements: 5.4, 10.3_

## Notes

- **Do not follow `nextsteps.md` directly.** It was verified against the code and is wrong on its highest-priority items: the `DbSecrets.cs` credential finding is a false positive, the `System.Drawing` Linux blocker is an unused import, the DI registrations it asks for already exist, and its suggested `IBookstoreConfiguration` code would not compile against the actual class. Appendix A of `requirements.md` records every correction.
- **Key names are the contract.** `BookstoreDatabaseConnection`, `Files/BucketName`, and `Authentication/Cognito/*` must not be renamed — the SSM parameter paths in `LoadAwsSsmParameters` and the CDK stacks that publish them depend on these exact strings.
- **Local mode must never require AWS.** Any change that makes a full-local run need credentials or a network call to AWS breaks the only configuration testable without cloud access (Property 1).
- **Two defects found during design, not in the report:** the middleware captive dependency (task 8) and the pipeline ordering bug (task 9). Both are latent — the app appears to work today.
- **One security item to verify, not assume:** the global `AuthorizeFilter` checks identity only. Task 10 must confirm the admin area enforces the `Administrators` role, or it is open to any signed-in customer.
- Task 7 needs SQL Server LocalDB. If it is unavailable, report that rather than switching providers, since a provider swap would invalidate the check.

## Manual Verification

Not executable by an agent — each needs a running environment, a live external dependency, or a browser. Track separately once tasks 1–20 are complete.

| Area | Checks | Requirements |
|---|---|---|
| Cognito auth | Redirect to hosted UI, callback establishes session, `OnTokenValidated` creates/updates the customer, sign-out clears session, admin role enforced independently | 3.1, 3.2, 3.5, 3.6 |
| S3 and Rekognition | Upload yields a well-formed CloudFront URL, delete succeeds, `DetectModerationLabelsAsync` still matches banned categories, credential chain resolves under SDK v4 | 4.1–4.5 |
| Magick.NET | Image resize behavior unchanged across the 14.6 → 14.16 bump | 4.6 |
| Static assets | No CSS/JS 404s on home and admin dashboard, client-side validation fires, antiforgery passes on POST, TempData banners survive redirects, seeded `/Content/Images/coverimages/...` paths resolve under `wwwroot` | 6.1–6.6 |
| User journeys | Search, add to cart, checkout, address create/update, resale submission, admin inventory create/update | 7.1–7.4 |
| Linux container | Image builds and serves requests with no `PlatformNotSupportedException` | 5.5 |

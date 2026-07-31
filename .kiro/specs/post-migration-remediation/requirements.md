# Requirements Document

## Introduction

The Bookstore solution was transformed from .NET Framework 4.8 (`Bookstore.Data`, `Bookstore.Domain`, `Bookstore.Web`) and net6.0 (`Bookstore.Cdk`) to net10.0. The transformation produced a clean build, but left runtime-only gaps: the application cannot create its database schema, a configuration-contract mismatch can throw at runtime, and the OWIN → ASP.NET Core authentication rewrite is unvalidated.

This spec covers the work required to take the solution from "compiles" to "runs correctly and is safe to deploy."

The transformation report `nextsteps.md` was used as a starting point but was independently verified against the code. **Several of its highest-priority claims are incorrect.** The verified baseline below supersedes that report, and the corrections are recorded in Appendix A so the scope is auditable.

## Verified Baseline

Confirmed by direct inspection of the code at spec authoring time:

| Area | Actual state |
|---|---|
| `Bookstore.Data/Migrations/` | Does not exist |
| `DesignTimeDbContextFactory` | Does not exist |
| `BookstoreDbInitializer.cs` | **Exists**, already uses EF Core `HasData`, seeds 24 reference-data rows + 8 books |
| `ApplicationDbContext.OnModelCreating` | Does **not** call `BookstoreDbInitializer.Seed(...)` — seed code is orphaned |
| `ApplicationDbContext` DI registration | **Already present** in `Bookstore.Web/Program.cs` |
| `IBookstoreConfiguration` DI registration | **Already present** in `Bookstore.Web/Program.cs` |
| `DbSecrets.cs` | Plain POCO, auto-properties only, **no hard-coded credentials** |
| `System.Drawing` in `HttpContextExtensions.cs` | Imported but **never used** — no drawing API called |
| Bundling (`Scripts.Render` / `BundleConfig`) | **Already absent** from all views and areas |
| AWS SDK | Already on v4 (`AWSSDK.S3` 4.0.101.4, `AWSSDK.Rekognition` 4.0.100.7) |
| AWS SDK client usage | Via injected `IAmazonS3` / `IAmazonRekognition`; no direct `AmazonS3Client` / `AmazonRekognitionClient` construction |
| `Cdklabs.CdkNag` | 3.0.1 (major bump from 2.x confirmed) |
| Test projects | **None exist** in `BobsBookstoreClassic.sln` |
| `Bookstore.Data/appsettings.json` | Empty (`{}`) |
| `Bookstore.Web` config keys | `ConnectionStrings:BookstoreDatabaseConnection`; settings under top-level `Authentication` / `Files` |

## Glossary

| Term | Definition |
|---|---|
| **Transformation report** | `nextsteps.md` at the repository root, generated at the end of the net10.0 migration. Treated as an unverified input, not as ground truth. |
| **Service mode** | The `Services:*` keys in `appsettings.json` (`Authentication`, `Database`, `FileService`, `ImageValidationService`, `LoggingService`), each set to `local` or `aws`, selecting between local stubs and AWS-backed implementations. |
| **Local mode** | All service-mode keys set to `local`. The app runs with no AWS dependency and no external identity provider. |
| **AWS mode** | A service-mode key set to `aws`, activating the AWS implementation and, for database/auth/files, SSM Parameter Store lookups at startup. |
| **Seed data** | The reference-data and book rows declared via EF Core `HasData` in `BookstoreDbInitializer.Seed`. |
| **Design-time factory** | An `IDesignTimeDbContextFactory<ApplicationDbContext>` implementation letting EF Core tooling construct the context outside the web host. |
| **Global AuthorizeFilter** | The MVC filter registered in `Program.cs` that makes authentication the default for every controller action unless `[AllowAnonymous]` is applied. |
| **Orphaned seed** | Seed code that exists and compiles but is never invoked from `OnModelCreating`, so it never reaches a migration. |
| **False positive** | A transformation-report finding that inspection of the code disproves. |
| **Pre-transformation baseline** | Synthesized CDK templates from before the migration, used as the diff target for infrastructure review. |

---

## Requirements

### Requirement 1: Database schema can be created and seeded

**User Story:** As a developer setting up the project, I want to create a working database from a clean checkout, so that I can run the application locally without hand-crafting schema.

The seed data already exists but is never invoked, and there is no migration or design-time factory. The application currently cannot start against an empty database.

#### Acceptance Criteria

1. WHEN `OnModelCreating` executes THEN `ApplicationDbContext` SHALL invoke the existing `BookstoreDbInitializer.Seed(modelBuilder)` so the seeded reference data and books are included in the model.
2. WHEN `dotnet ef dbcontext info` is run against `Bookstore.Data` THEN the command SHALL succeed, resolving the context at design time.
3. WHERE a design-time factory is required, the factory SHALL read the connection string using the key `BookstoreDatabaseConnection` (NOT `DefaultConnection`), matching the key actually used by `Bookstore.Web/appsettings.json` and `Program.cs`.
4. WHEN an initial migration is generated THEN the migration SHALL include all 8 `DbSet` entities, the `ReferenceDataItem` → `ReferenceData` table mapping, the composite `ShoppingCartItem` key, and the unique index on `Customer.Sub`.
5. WHEN `dotnet ef database update` is applied to an empty database THEN the schema SHALL be created and the seed rows SHALL be present with their explicit IDs (1–24 reference data, 1–8 books).
6. IF automatic migration at startup is desired THEN the decision SHALL be made explicitly and documented, since the legacy auto-create behavior no longer exists.

---

### Requirement 2: Configuration contract is internally consistent

**User Story:** As an operator, I want configuration lookups to resolve correctly in every service mode, so that the app does not throw on first use of a configured feature.

`BookstoreConfiguration` populates its settings dictionary from `configuration.GetSection("AppSettings")`, but `Bookstore.Web/appsettings.json` has **no `AppSettings` section** — it declares `Authentication` and `Files` at the top level. `GetSetting` uses a raw dictionary indexer, so a miss throws `KeyNotFoundException` rather than returning null. This is a latent defect not identified in the transformation report.

#### Acceptance Criteria

1. WHEN `GetSetting("Files/BucketName")` is called with `Services:FileService` set to `local` and no SSM population THEN the system SHALL NOT throw an unhandled `KeyNotFoundException`.
2. THE settings source in `BookstoreConfiguration` SHALL be reconciled with the actual `appsettings.json` layout, either by reading the top-level sections the file declares or by restructuring the file under `AppSettings`.
3. WHEN a configuration key is absent THEN `GetSetting` SHALL fail with a diagnostic that names the missing key, rather than a bare `KeyNotFoundException`.
4. WHEN the application runs in full `local` mode THEN no AWS SSM call SHALL be attempted and startup SHALL succeed without AWS credentials.
5. THE empty `Bookstore.Data/appsettings.json` SHALL either be populated with the keys the design-time factory needs or removed if it serves no purpose.
6. THE existing environment-variable override behavior in `BookstoreConfiguration` SHALL be preserved.

---

### Requirement 3: Authentication works end to end

**User Story:** As a user, I want to sign in and reach the pages I am entitled to, so that I can use the store.

This is the largest behavioral change in the migration. `Program.cs` also adds a **global `AuthorizeFilter`**, meaning every controller requires authentication by default — a change the transformation report did not flag.

#### Acceptance Criteria

1. WHEN `Services:Authentication` is `aws` AND an unauthenticated user requests a protected route THEN the system SHALL redirect to the Cognito hosted UI and return to the app with an authenticated session.
2. WHEN a Cognito token is validated THEN the `OnTokenValidated` handler SHALL create or update the customer record via `ICustomerService` without throwing.
3. WHEN `Services:Authentication` is `local` THEN `LocalAuthenticationMiddleware` SHALL establish a usable principal and no external IdP call SHALL be made.
4. WHEN the global `AuthorizeFilter` is active THEN every route intended to be publicly reachable (home, search, book browsing, error pages, auth callbacks) SHALL be audited and marked `[AllowAnonymous]` where appropriate.
5. WHEN a user signs out THEN the session SHALL be cleared and the user SHALL be redirected correctly.
6. WHERE the Admin area enforces elevated access, THAT enforcement SHALL be verified independently of baseline authentication.
7. THE Cognito configuration key names actually used by `Program.cs` (`Authentication/Cognito/LocalClientId`, `Authentication/Cognito/MetadataAddress`) SHALL be treated as the contract.

---

### Requirement 4: AWS SDK v4 call sites are correct

**User Story:** As a developer, I want the S3 and Rekognition integrations to work against SDK v4, so that file upload and image moderation do not fail at runtime.

Packages are already on v4. Because clients are injected as interfaces, the audit surface is narrow and specific.

#### Acceptance Criteria

1. THE `S3FileService` use of `TransferUtility`, `TransferUtilityUploadRequest`, and `DeleteObjectRequest` SHALL be verified against SDK v4 behavior.
2. THE `RekognitionImageValidationService` use of `DetectModerationLabelsAsync` and `DetectModerationLabelsRequest` SHALL be verified against SDK v4, including the shape of `ModerationLabels` in the response.
3. WHEN a book cover is uploaded in `aws` file-service mode THEN the object SHALL be stored in S3 and the returned CloudFront URL SHALL be well formed.
4. WHEN an image is submitted for validation THEN banned-category matching SHALL continue to behave as before the upgrade.
5. WHEN the app runs under an IAM role, environment variables, or a local credentials file THEN credential resolution SHALL succeed under the v4 resolution order.
6. THE `Magick.NET` image resize path SHALL be exercised to confirm the 14.6 → 14.16 bump introduced no behavioral change.

---

### Requirement 5: Linux and container readiness

**User Story:** As a release engineer, I want the container image to run on Linux, so that deployment targets are unconstrained.

The reported `System.Drawing` blocker does not exist in the form described — the import is unused. The remediation is removing dead code, not adopting an imaging library.

#### Acceptance Criteria

1. THE unused `System.Drawing` import in `Bookstore.Web/Helpers/HttpContextExtensions.cs` SHALL be removed, along with any other unused imports in that file.
2. THE solution SHALL continue to build with zero errors and zero warnings after import removal.
3. NO `SkiaSharp` or `System.Drawing.Common` dependency SHALL be added, since no drawing API is called.
4. THE residual `Web.config`, `Web.Debug.config`, and `Web.Release.config` files in `Bookstore.Web` SHALL be evaluated and removed if the ASP.NET Core hosting model does not require them.
5. WHEN the container image is built and run THEN the application SHALL start and serve requests without a `PlatformNotSupportedException`.
6. WHERE the app runs behind a load balancer or reverse proxy, forwarded-headers handling SHALL be configured so HTTPS redirection does not loop.

---

### Requirement 6: Static assets and view behavior

**User Story:** As a user, I want pages to render fully with working client-side validation, so that the UI is usable.

Bundling call sites are already gone; this reduces to asset-path and view-behavior verification.

#### Acceptance Criteria

1. WHEN the home page and Admin dashboard are loaded THEN no CSS or JS request SHALL return 404.
2. THE shared layouts and validation partials SHALL resolve asset paths through Razor path helpers rather than hard-coded absolute paths.
3. WHEN a form with validation is submitted THEN client-side validation SHALL fire.
4. WHEN a POST form is submitted THEN ASP.NET Core antiforgery validation SHALL pass.
5. WHEN a redirect carries a notification THEN the banner partials SHALL still display it under the ASP.NET Core TempData provider.
6. WHERE seeded book cover paths point at `/Content/Images/coverimages/...`, THOSE paths SHALL resolve under the `wwwroot` layout.

---

### Requirement 7: Core user journeys are validated

**User Story:** As a product owner, I want the main flows exercised after the migration, so that regressions are caught before release.

EF Core lazy loading is opt-in, so navigation properties that previously loaded implicitly may now be null.

#### Acceptance Criteria

1. WHEN a user searches, adds to cart, and completes checkout THEN each step SHALL succeed and persist correctly.
2. WHEN a user creates or updates an address THEN the change SHALL persist.
3. WHEN a user submits a resale offer THEN the offer SHALL be created.
4. WHEN an admin creates or updates inventory THEN the change SHALL persist.
5. THE repository queries SHALL be audited for reliance on lazy loading, and explicit `Include` calls SHALL be added where navigation properties are required.
6. WHEN pagination is used THEN `PaginatedList<>` SHALL return correct counts and page boundaries.

---

### Requirement 8: Automated test baseline

**User Story:** As a maintainer, I want automated coverage of the migrated behavior, so that validation is repeatable rather than manual.

The solution contains **no test projects**, so the report's instruction to run existing tests is vacuous. Manual validation alone cannot protect this much changed behavior.

#### Acceptance Criteria

1. THE solution SHALL gain at least one test project wired into `BobsBookstoreClassic.sln`.
2. WHEN `dotnet test` is run THEN it SHALL execute and report results rather than finding no tests.
3. THE configuration-resolution behavior in Requirement 2 SHALL be covered by tests, including the missing-key path.
4. THE seed-data wiring in Requirement 1 SHALL be covered by a test asserting seeded entities are present in the model.
5. WHERE repository queries were changed for eager loading, THOSE changes SHALL be covered against an in-memory or test database.

---

### Requirement 9: Infrastructure changes are reviewed before deployment

**User Story:** As an operator, I want to see exactly what the CDK package upgrades change, so that no unintended infrastructure drift is applied.

`Cdklabs.CdkNag` crossed a major version boundary (2.x → 3.0.1).

#### Acceptance Criteria

1. WHEN `cdk synth` is run THEN it SHALL complete without error on net10.0.
2. THE synthesized templates SHALL be diffed against a pre-transformation baseline and every difference SHALL be explained.
3. THE cdk-nag v3 migration notes SHALL be reviewed for changes to rule packs, suppression APIs, and `NagPack` constructors, and `GlobalSuppressions.cs` plus stack suppressions SHALL be updated if required.
4. WHEN cdk-nag runs THEN previously passing rules SHALL still pass, or each new finding SHALL be triaged.
5. NO `cdk deploy` against a shared or production environment SHALL occur as part of this spec without explicit operator approval.

---

### Requirement 10: Secrets handling posture

**User Story:** As a security reviewer, I want to confirm no credentials are committed, so that the repository is safe to distribute.

`DbSecrets.cs` was inspected and contains **no hard-coded credentials** — it is a POCO whose properties are populated at runtime. The transformation report's "Critical" finding here is a false positive. The remaining concern is ensuring secrets stay out of source as configuration moves into `appsettings.json`.

#### Acceptance Criteria

1. THE false-positive finding against `DbSecrets.cs` SHALL be recorded so it is not re-raised, and `DbSecrets` SHALL remain free of literal credential values.
2. THE committed connection string SHALL remain a local development value only (currently LocalDB with integrated security, containing no password).
3. WHEN the application runs outside development THEN the connection string SHALL be supplied via environment variable, SSM, or Secrets Manager rather than a committed file.
4. NO real client secret, bucket name, or Cognito identifier SHALL be committed; placeholder values SHALL be retained in the checked-in `appsettings.json`.
5. THE `.gitignore` SHALL be verified to exclude environment-specific override files.

---

## Out of Scope

- Adding an imaging library to `Bookstore.Web` (no drawing API is used).
- Re-implementing seed data from source-control history (it already exists and only needs wiring).
- Adding DI registrations for `ApplicationDbContext` or `IBookstoreConfiguration` (already present).
- Removing bundling call sites (already absent).
- Feature work or UI redesign beyond restoring migrated behavior.
- Executing `cdk deploy` against shared or production environments.

## Appendix A — Corrections to `nextsteps.md`

Recorded because these corrections are the reason this spec's scope differs from the report. Acting on the report as written would have added unnecessary dependencies and introduced build breaks.

| Report item | Report claim | Verified reality |
|---|---|---|
| §1 (Critical) | Hard-coded credentials in `DbSecrets.cs` | False positive. POCO with auto-properties, no literals. |
| §3 | Seed data removed, re-implement from history | `BookstoreDbInitializer.cs` exists with `HasData`; it is simply never called. |
| §8 | Register `ApplicationDbContext` | Already registered in `Program.cs`. |
| §9 | Register `IBookstoreConfiguration` | Already registered. The report's suggested `IOptions` code is incompatible with the actual `BookstoreConfiguration(IConfiguration)` class and would not compile. |
| §2 | Design-time factory using `DefaultConnection` | Correct that the factory is missing, but the key is `BookstoreDatabaseConnection`. |
| §5/§6 | Audit `AmazonS3Client` / `DetectLabels` call sites | No direct client construction; clients are injected. Rekognition uses `DetectModerationLabelsAsync`, not `DetectLabels`. |
| §7/§10 | Config keys `DefaultConnection`, `Bookstore`, `S3BucketName`, `Authority`, `ClientSecret` | None of these key names exist in this codebase. |
| §11 | `System.Drawing` will crash on Linux; adopt SkiaSharp | Import is unused; no drawing API is called. Fix is deleting the import. |
| §12 | Confirm bundling call sites removed | Already confirmed absent. |
| Validation §4 | Run existing tests | No test projects exist in the solution. |
| — | Not mentioned | A global `AuthorizeFilter` now makes every controller require auth by default. |
| — | Not mentioned | `BookstoreConfiguration` reads an `AppSettings` section that does not exist in `appsettings.json`, and `GetSetting` throws on a miss. |

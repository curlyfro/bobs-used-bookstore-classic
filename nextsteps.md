# Next Steps

## Transformation Context
- **Solution**: Bookstore
- **Source Framework**: .NET Framework 4.8 (Bookstore.Data, Bookstore.Domain, Bookstore.Web); net6.0 (Bookstore.Cdk)
- **Target Framework**: net10.0
- **Projects Transformed**: 4 — Bookstore.Cdk, Bookstore.Data, Bookstore.Domain, Bookstore.Web
- **Transformation Date**: 2026-07-30

## Priority Summary

All four projects build cleanly with zero errors. There are no compile-time blockers. Remaining work is runtime validation, security hardening, and a small number of cross-cutting code changes. Recommended order:

1. **Critical — Security: Remove hard-coded credentials** from `Bookstore.Domain/AdminUser/DbSecrets.cs` before this codebase touches any environment. This is a pre-condition for all other work.
2. **Highest risk — Authentication**: The OWIN → ASP.NET Core OpenID Connect rewrite in `Bookstore.Web` is the largest behavioral change. Validate the full AWS Cognito auth flow end-to-end immediately after secrets are resolved.
3. **High — EF Core data layer**: `Bookstore.Data` has no migrations folder and no seed data. The application cannot start against a fresh database until an initial migration is generated and `BookstoreDbInitializer` seed logic is re-implemented.
4. **High — DI wiring**: `ApplicationDbContext`, `IBookstoreConfiguration`, and `BookstoreConfiguration` must be registered in `Bookstore.Web/Program.cs` before any runtime path through the data layer will succeed.
5. **Medium — AWS SDK v4 audit**: Both `Bookstore.Data` and `Bookstore.Web` upgraded from AWSSDK v3 → v4. Breaking API changes will only surface at runtime; audit S3 and Rekognition call sites before integration testing.
6. **Medium — Cross-platform drawing**: `System.Drawing` in `Bookstore.Web/Helpers/HttpContextExtensions.cs` will crash on Linux. Resolve before deploying to any Linux host.
7. **Lower — CDK synthesis diff**: `Bookstore.Cdk` built cleanly but `Cdklabs.CdkNag` crossed a major version boundary. Run `cdk synth` and diff the output before any infrastructure deployment.

## Current Build Status

All four projects built successfully at the end of transformation with **0 errors and 0 warnings**. No code changes were required to reach a clean build state.

## Remaining Build Errors

None. The solution builds successfully.

## Incomplete Transformations

### Bookstore.Data — EF Core migrations and seeding not implemented
The legacy `IDatabaseInitializer`-based `BookstoreDbInitializer` class was removed as part of the EF6 → EF Core rewrite. No `Migrations/` folder was created during transformation. The application cannot create or update the database schema until:
- A `DesignTimeDbContextFactory` is added (if `Bookstore.Data` has no startup project).
- An initial migration is generated via `dotnet ef migrations add`.
- Seed data previously in `BookstoreDbInitializer` is re-implemented via `HasData` or migration-based seeding.

### Bookstore.Web — OWIN/MVC5 → ASP.NET Core rewrite
The auth pipeline (OWIN OpenID Connect → ASP.NET Core OpenID Connect), routing, and static-asset layout were all rewritten. The build is clean, but runtime validation of every user journey is required. Bundle/minification (`BundleConfig` / `Scripts.Render`) was removed; residual call sites in views must be confirmed absent.

## Package Issues

| Package | Old Version | New Version | Action Required |
|---|---|---|---|
| `Cdklabs.CdkNag` | 2.35.66 | 3.0.1 | **Major version bump.** Review [v3 changelog](https://github.com/cdklabs/cdk-nag/releases) for breaking changes to rule packs and suppression APIs. Run `cdk synth` and diff templates before any CDK deploy. |
| `AWSSDK.S3` | v3.x | v4.x | **Major version bump** (affects Bookstore.Data and Bookstore.Web). Audit all `AmazonS3Client` call sites against the [AWS SDK for .NET v4 migration guide](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/migration-guide.html). |
| `AWSSDK.Rekognition` | v3.x | v4.x | **Major version bump** (affects Bookstore.Data and Bookstore.Web). Audit all `AmazonRekognitionClient` / `DetectLabelsRequest` call sites. |
| `AWSSDK.CognitoIdentity`, `AWSSDK.CognitoIdentityProvider`, `AWSSDK.Extensions.NETCore.Setup` | v3.x | v4.x | **Major version bump** (affects Bookstore.Web). Verify credential chain and DI registration still behave as expected. |
| `Amazon.Jsii.Analyzers` (Bookstore.Cdk) | `*` (floating) | 1.139.0 (pinned) | Intentional pin — no action required. Be aware if team policy requires latest. |
| `System.Configuration.ConfigurationManager` (Bookstore.Data) | retained | 9.0.4 | Verify this is still needed after `IConfiguration` adoption. Remove if no code references `ConfigurationManager` directly. |

## Code Changes Required

### Security

#### 1. Remove hard-coded credentials — `Bookstore.Domain/AdminUser/DbSecrets.cs`
Inspect every field and property for embedded connection strings, passwords, or API keys. Replace with one of:
- **Development**: .NET User Secrets (`dotnet user-secrets init` in `Bookstore.Web`).
- **Production**: Environment variables or AWS Secrets Manager, injected via `IConfiguration`.

Refactor `DbSecrets` to accept values via constructor injection rather than embedding literals.

---

### Bookstore.Data

#### 2. Add a `DesignTimeDbContextFactory`
**New file**: `Bookstore.Data/DesignTimeDbContextFactory.cs`
```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace Bookstore.Data;

public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext(string[] args)
    {
        var config = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: false)
            .Build();

        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        optionsBuilder.UseSqlServer(config.GetConnectionString("DefaultConnection"));

        return new ApplicationDbContext(optionsBuilder.Options);
    }
}
```

#### 3. Re-implement seed data — `Bookstore.Data/ApplicationDbContext.cs`
Inside `OnModelCreating(ModelBuilder modelBuilder)`, add `.HasData(…)` for every entity that previously had seed rows in `BookstoreDbInitializer`. Retrieve original values from source-control history of the deleted class:
```csharp
modelBuilder.Entity<Book>().HasData(
    new Book { Id = 1, Title = "…", /* remaining properties */ },
    /* … */
);
```

#### 4. Generate the initial EF Core migration
```bash
dotnet ef migrations add InitialCreate --project Bookstore.Data --startup-project Bookstore.Web
dotnet ef database update              --project Bookstore.Data --startup-project Bookstore.Web
```

#### 5. Audit AWSSDK v4 breaking changes — S3
**File**: `Bookstore.Data/Services/S3FileService.cs` (name may vary)
- Verify `AmazonS3Client` constructor signatures (credential/region arguments changed in v4).
- Confirm `PutObjectRequest`, `GetObjectRequest`, `DeleteObjectRequest` property names are unchanged.
- Add `CancellationToken` parameters to all public methods that call SDK async methods.

#### 6. Audit AWSSDK v4 breaking changes — Rekognition
Locate all files in `Bookstore.Data` that reference `AmazonRekognitionClient`. Apply the same v3→v4 review. Pay particular attention to `DetectLabelsRequest`/`DetectLabelsResponse` shape changes.

#### 7. Verify `appsettings.json` key names — `Bookstore.Data/appsettings.json`
Confirm the file contains a properly structured `ConnectionStrings` section and an application-config section that matches what `ApplicationDbContext` and `BookstoreConfiguration` expect:
```json
{
  "ConnectionStrings": {
    "DefaultConnection": "Server=…;Database=Bookstore;…"
  },
  "Bookstore": {
    "S3BucketName": "…",
    "RekognitionRegion": "…"
  }
}
```

---

### Bookstore.Web

#### 8. Register `ApplicationDbContext` — `Bookstore.Web/Program.cs`
```csharp
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection")));
```

#### 9. Register `IBookstoreConfiguration` — `Bookstore.Web/Program.cs`
```csharp
builder.Services.Configure<BookstoreConfiguration>(
    builder.Configuration.GetSection("Bookstore"));
builder.Services.AddSingleton<IBookstoreConfiguration>(sp =>
    sp.GetRequiredService<IOptions<BookstoreConfiguration>>().Value);
```
Confirm the section name `"Bookstore"` matches the key used in `Bookstore.Data/appsettings.json`.

#### 10. AWS Cognito OpenID Connect configuration — `Bookstore.Web/appsettings.json`
Verify (and populate if absent):
```json
{
  "Authentication": {
    "Cognito": {
      "Authority": "https://cognito-idp.<region>.amazonaws.com/<user-pool-id>",
      "ClientId": "<app-client-id>",
      "ClientSecret": "<app-client-secret>",
      "ResponseType": "code",
      "MetadataAddress": "https://cognito-idp.<region>.amazonaws.com/<user-pool-id>/.well-known/openid-configuration"
    }
  }
}
```
Confirm the redirect URI registered in the Cognito App Client matches the application's base URL + `/signin-oidc`.

#### 11. Resolve cross-platform drawing — `Bookstore.Web/Helpers/HttpContextExtensions.cs`
`System.Drawing` is referenced starting at line 2. Choose one option:

- **Option A (Windows-only)**: Add `<PackageReference Include="System.Drawing.Common" Version="10.0.*" />` to `Bookstore.Web.csproj`.
- **Option B (cross-platform, recommended)**: Replace `System.Drawing` usage with [SkiaSharp](https://github.com/mono/SkiaSharp) (`SKBitmap`, `SKCanvas`, `SKImage`). Add `<PackageReference Include="SkiaSharp" Version="3.*" />`.

#### 12. Confirm bundle/minification call sites are removed
Search all view files for residual `BundleConfig`-era render calls:
```bash
grep -r "Scripts\.Render\|Styles\.Render" Bookstore.Web/Views/ Bookstore.Web/Areas/
```
Replace any remaining occurrences with direct `<script>` / `<link>` tags referencing files in `wwwroot/`, or integrate an ASP.NET Core-compatible bundler (e.g. [LigerShark.WebOptimizer](https://github.com/ligershark/WebOptimizer)).

#### 13. Audit static asset paths in shared layouts
Spot-check the following files to ensure all `<link>`, `<script>`, and `<img>` attributes use `~/` Razor path helpers (`asp-href`, `asp-src`, or `@Url.Content("~/…")`):
- `Views/Shared/_Layout.cshtml`
- `Areas/Admin/Views/Shared/_Layout.cshtml`
- `Views/Shared/_ValidationScriptsPartial.cshtml`
- `Areas/Admin/Views/Shared/_ValidationScriptsPartial.cshtml`

---

### Bookstore.Cdk

#### 14. Review `Cdklabs.CdkNag` v3 breaking changes
Review the [cdk-nag v3 release notes](https://github.com/cdklabs/cdk-nag/releases) for changes to rule pack names, suppression APIs, or `NagPack` constructor signatures. Update any suppression calls in the CDK stack definitions if required before running `cdk synth`.

## Validation & Testing

### 1. Build verification
```bash
dotnet build Bookstore.sln
```
Expected: 0 errors, 0 warnings across all four projects.

### 2. EF Core tooling check
```bash
dotnet ef dbcontext info --project Bookstore.Data --startup-project Bookstore.Web
```
Confirms the `DbContext` can be instantiated at design time before attempting migration generation.

### 3. Migration generation and database update
```bash
dotnet ef migrations add InitialCreate --project Bookstore.Data --startup-project Bookstore.Web
dotnet ef database update              --project Bookstore.Data --startup-project Bookstore.Web
```

### 4. Run existing tests
```bash
dotnet test Bookstore.sln
```

### 5. CDK synthesis and diff (Bookstore.Cdk)
```bash
cd Bookstore.Cdk
cdk synth
diff cdk.out/<StackName>.template.json <pre-transformation-baseline>/<StackName>.template.json
cdk diff   # against dev/staging environment
```
Confirm no unexpected resource additions, deletions, or property changes. Verify all previously passing cdk-nag rules still pass.

### 6. Manual validation — Authentication (Bookstore.Web)
- Navigate to any `[Authorize]`-protected route; confirm redirect to AWS Cognito hosted UI.
- Complete login with a valid Cognito test user; confirm redirect back with authenticated session.
- Confirm logout clears the session and redirects correctly.
- Verify Admin area role/claim-based access is enforced separately.

### 7. Manual validation — Static assets (Bookstore.Web)
- Load home page (`/`) and Admin dashboard; open browser DevTools Network tab.
- Confirm no 404s for `.css` or `.js` resources.
- Confirm client-side validation works on forms (jQuery Validation served from `wwwroot/`).

### 8. Manual validation — Core user journeys (Bookstore.Web + Bookstore.Data)
- Search for a book (`/Search/Index`).
- Add to cart and proceed through checkout (`/Checkout/Index` → `/Checkout/Finished`).
- Create/update an address (`/Address/CreateUpdate`).
- Submit a resale listing (`/Resale/Create`).
- Admin: create/update an inventory item (`/Admin/Inventory/CreateUpdate`).
- S3 upload, download, and delete operations.
- Rekognition label detection on book cover images.
- Magick.NET image processing (v14.6 → v14.16 minor bump — confirm pixel/format API calls behave correctly).

### 9. Behavioral changes to watch for
- **EF Core lazy loading is opt-in**: Navigation properties previously loaded lazily will now return `null`/empty. Add explicit `.Include()` calls or enable lazy-loading proxies where needed.
- **No auto-create/auto-migrate on startup**: The `BookstoreDbInitializer` behavior is gone. Add an explicit `context.Database.MigrateAsync()` call in `Program.cs` startup if automatic migration at launch is desired.
- **Session/cookie names changed**: ASP.NET Core uses different default cookie names than OWIN. Instruct QA testers to clear cookies before testing.
- **TempData provider**: ASP.NET Core defaults TempData to cookies (not session). Verify notification/message banner behavior across redirects (see `_Notification.cshtml`, `_MessageBanner.cshtml`).
- **Antiforgery**: ASP.NET Core's built-in antiforgery replaces MVC 5's `@Html.AntiForgeryToken()`. Confirm all POST forms render and validate correctly.
- **AWS SDK v4 credential chain**: The default credential resolution order changed in v4. Confirm IAM role, environment variables, or `~/.aws/credentials` are still resolved correctly in all environments.

## Deployment Considerations

- **Runtime requirement**: All projects now target net10.0. The .NET 10 runtime (or SDK for CDK workstations) must be installed on all developer machines, CI agents, and hosting environments.
- **Secrets must not be in source**: `Bookstore.Domain/AdminUser/DbSecrets.cs` must be cleaned before any artifact is built for deployment. Use .NET User Secrets (development), environment variables, or AWS Secrets Manager (production).
- **Connection strings**: Now in `appsettings.json`. Override in non-development environments via the environment variable `ConnectionStrings__DefaultConnection` or `appsettings.Production.json`. Do not commit environment-specific secrets to source control.
- **EF Core migrations must run before deployment**: The legacy auto-create/seed behavior is gone. Run `dotnet ef database update` as part of the deployment pipeline, or call `context.Database.MigrateAsync()` at application startup.
- **Linux deployment**: `System.Drawing` in `Bookstore.Web/Helpers/HttpContextExtensions.cs` will throw `PlatformNotSupportedException` on Linux without `System.Drawing.Common` or a SkiaSharp replacement (see Code Changes §11). Resolve before deploying to any Linux host.
- **IIS hosting**: Ensure the `web.config` generated by `dotnet publish` (ASP.NET Core Module v2, in-process) is present and the IIS Application Pool is set to **No Managed Code**. `System.Web` is no longer used.
- **HTTPS / reverse proxy**: ASP.NET Core's HTTPS redirection middleware is active. Configure `ForwardedHeaders` middleware if the application sits behind a load balancer or reverse proxy, and ensure `X-Forwarded-Proto` is forwarded to avoid redirect loops.
- **appsettings per environment**: The `Web.config` transform system no longer applies. Supply environment-specific values via `appsettings.Production.json`, environment variables, or AWS SSM Parameter Store.
- **CDK deployment**: Requires .NET 10 SDK on workstations and pipeline agents running `cdk synth` / `cdk deploy`. Run `cdk synth` and diff templates (step 5 above) before any CDK deployment to confirm no infrastructure drift from the package upgrades.
- **`appsettings.json` publish**: Verify `<CopyToPublishDirectory>` is not overridden to `Never` in any custom publish profile. SDK-style projects include it by default.

---

_1 project had no designated next steps (transformed cleanly with no remaining work) and are not listed above. 4 of 5 projects had follow-up items._

# Design Document

## Overview

This design turns the ten requirements in `requirements.md` into a concrete technical approach for taking the net10.0 Bookstore solution from "compiles cleanly" to "runs correctly and is safe to deploy."

The work splits into four layers, ordered by dependency:

1. **Data layer** — wire the orphaned seed, add a design-time factory, generate the initial migration. Nothing else can be validated until the app can create a database.
2. **Configuration layer** — reconcile the `AppSettings` section mismatch and make missing-key failures diagnosable. Auth and file services both read through this layer, so it must be correct before they can be tested.
3. **Web layer** — fix the middleware captive dependency and pipeline ordering, remove dead code, validate auth and journeys.
4. **Infrastructure and verification** — test project, CDK template diff.

Verified baseline at design time: `dotnet build BobsBookstoreClassic.sln` succeeds with **0 warnings, 0 errors** in ~7s. All five projects target net10.0. This design does not need to fix any compile error.

## Architecture

### Current startup flow

`Bookstore.Web/Program.cs` composes the app in this order:

```
NLog  →  Autofac container  →  BookstoreConfiguration (+ optional SSM load)
      →  AddDbContext        →  AWS services (conditional)
      →  Authentication (conditional)  →  MVC + global AuthorizeFilter
      →  build  →  UseHttpsRedirection → UseStaticFiles → UseRouting
      →  UseAuthentication → UseAuthorization → [LocalAuthenticationMiddleware] → MapControllerRoute
```

Service selection is driven by five `Services:*` keys, each `local` or `aws`. This dual-mode design is the core architectural constraint: **every change must keep full-local mode working with no AWS credentials**, because that is the only mode testable without cloud access.

### Design principles for this work

- **Preserve the dual-mode contract.** No change may make local mode require AWS.
- **Prefer the smallest correct change.** Where the transformation report proposed replacing a component, this design wires up or repairs what already exists.
- **Keep existing key names.** `BookstoreDatabaseConnection`, `Files/BucketName`, `Authentication/Cognito/*` are the contract. Renaming them would break the SSM parameter paths in `LoadAwsSsmParameters` and the CDK stacks that publish them.
- **Fail loudly at startup, not deep in a request.** Configuration problems should surface during composition where possible.

---

## Components and Interfaces

### 1. Seed wiring — `ApplicationDbContext`

**Requirement 1.** `BookstoreDbInitializer.Seed(ModelBuilder)` exists and is correct but is never called.

Seed integrity was verified against the entity constructors. `Book`'s 12-parameter constructor maps positionally to `(name, author, ISBN, publisherId, bookTypeId, genreId, conditionId, price, quantity, year, summary, coverImageUrl)`, and every foreign key in the seed lands in the right reference-data ID band:

| Band | IDs | Used by seed as |
|---|---|---|
| BookType | 1–3 | `bookTypeId` |
| Condition | 4–7 | `conditionId` |
| Genre | 8–14 | `genreId` |
| Publisher | 15–24 | `publisherId` |

Change: append a single call at the end of `OnModelCreating`, after the existing entity configuration so relationships are established before seed rows are attached.

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    // ... existing configuration unchanged ...

    BookstoreDbInitializer.Seed(modelBuilder);
}
```

`ReferenceDataItem` has a private parameterless constructor and `Book` a protected one, both required by EF Core. `HasData` is given fully-constructed instances with explicit `Id` values, so no shadow-state or key-generation problems arise.

### 2. Design-time factory — new `Bookstore.Data/DesignTimeDbContextFactory.cs`

**Requirement 1.2, 1.3.** EF Core tooling must construct the context without booting the web host. The transformation report's version reads `DefaultConnection`, which does not exist here.

Design decision: read configuration from the **`Bookstore.Web` project directory**, not `Bookstore.Data`. `Bookstore.Data/appsettings.json` is empty, and the connection string legitimately lives with the startup project. Resolving against the startup project keeps one source of truth.

```csharp
public class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<ApplicationDbContext>
{
    public ApplicationDbContext CreateDbContext(string[] args)
    {
        var basePath = Directory.GetCurrentDirectory();

        var configuration = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .Build();

        var connectionString =
            configuration.GetConnectionString("BookstoreDatabaseConnection")
            ?? throw new InvalidOperationException(
                "Connection string 'BookstoreDatabaseConnection' not found. Run EF tooling with " +
                "--startup-project app/Bookstore.Web, or set " +
                "ConnectionStrings__BookstoreDatabaseConnection.");

        var optionsBuilder = new DbContextOptionsBuilder<ApplicationDbContext>();
        optionsBuilder.UseSqlServer(connectionString);

        return new ApplicationDbContext(optionsBuilder.Options);
    }
}
```

`optional: true` plus an explicit throw gives a message that names the missing key and the fix, rather than a `FileNotFoundException` on `appsettings.json`.

`Microsoft.EntityFrameworkCore.Design` must be added to `Bookstore.Data.csproj` as a `PrivateAssets="all"` reference so it does not flow to consumers:

```xml
<PackageReference Include="Microsoft.EntityFrameworkCore.Design" Version="10.0.10">
  <PrivateAssets>all</PrivateAssets>
  <IncludeAssets>runtime; build; native; contentfiles; analyzers; buildtransitive</IncludeAssets>
</PackageReference>
```

### 3. Initial migration

**Requirement 1.4, 1.5.** Generated, not hand-written:

```
dotnet ef migrations add InitialCreate --project app/Bookstore.Data --startup-project app/Bookstore.Web
```

The generated migration must be reviewed to confirm it contains all 8 `DbSet` entities, the `ReferenceDataItem` → `ReferenceData` table rename, the composite `ShoppingCartItem` key on `(Id, ShoppingCartId)` with `ValueGeneratedOnAdd` on `Id`, the unique index on `Customer.Sub` typed `nvarchar(450)`, `Restrict` delete behavior on all `Book`/`Offer`/`Order` foreign keys, and 32 `InsertData` rows.

**Requirement 1.6** — startup auto-migration decision: **do not** call `Database.MigrateAsync()` at startup. Rationale: the app runs on ECS where multiple tasks start concurrently, and concurrent migration is a known failure mode. Migration belongs in the deployment pipeline as a discrete step. This is a deliberate divergence from the legacy auto-create behavior and will be recorded in the README.

### 4. Configuration contract — `BookstoreConfiguration`

**Requirement 2.** Two defects, both real and both missed by the transformation report.

**Defect A — section mismatch.** The constructor reads `configuration.GetSection("AppSettings")`, but `Bookstore.Web/appsettings.json` declares `Authentication` and `Files` at the top level. No `AppSettings` section exists, so the settings dictionary is populated only by `AddSetting` calls from SSM.

Consequence: in `aws` mode SSM fills the dictionary and lookups succeed. In `local` mode with `Services:FileService` set to `aws`, or any mode where SSM has not run, `GetSetting("Files/BucketName")` throws.

**Defect B — indexer throws.** `GetSetting` and `GetConnectionString` use raw dictionary indexers, so a miss produces a bare `KeyNotFoundException` naming nothing useful.

Design decision: **flatten the configuration into the same slash-delimited key space the SSM loader already uses**, rather than restructuring `appsettings.json` under an `AppSettings` node. Rationale: `LoadAwsSsmParameters` strips the `/BobsBookstore/` root and stores keys like `Authentication/Cognito/LocalClientId` and `Files/BucketName`. The JSON file already mirrors that shape as nested sections. Flattening `Authentication:Cognito:LocalClientId` to `Authentication/Cognito/LocalClientId` makes the JSON and SSM paths converge on one key space, so callers such as `S3FileService` and `Program.cs` need no change.

```csharp
public BookstoreConfiguration(IConfiguration configuration)
{
    // Flatten the whole configuration tree into the slash-delimited key space
    // used by the SSM parameter loader, so JSON and SSM agree.
    foreach (var kvp in configuration.AsEnumerable())
    {
        if (kvp.Value is null) continue;
        _appSettings[kvp.Key.Replace(':', '/')] = kvp.Value;
    }

    // Retain the legacy AppSettings section for backward compatibility.
    foreach (var child in configuration.GetSection("AppSettings").GetChildren())
    {
        _appSettings[child.Key] = child.Value;
    }

    // Environment variables take precedence, matching prior behavior.
    foreach (var key in _appSettings.Keys.ToList())
    {
        var fromEnv = Environment.GetEnvironmentVariable(key);
        if (fromEnv is not null) _appSettings[key] = fromEnv;
    }

    foreach (var child in configuration.GetSection("ConnectionStrings").GetChildren())
    {
        _connectionStrings[child.Key] = child.Value;
    }
}
```

Lookups become diagnosable (**Requirement 2.3**):

```csharp
public string GetSetting(string key)
{
    if (!_appSettings.TryGetValue(key, out var value))
    {
        throw new ConfigurationKeyNotFoundException(key, _appSettings.Keys);
    }
    return value;
}
```

`ConfigurationKeyNotFoundException` is a new exception type in `Bookstore.Data` whose message names the missing key and lists the available keys under the same prefix. It must not include values, only key names, so credentials cannot leak into logs. `GetConnectionString` gets the same treatment.

Because SSM `AddSetting` calls still land in the same dictionary and still win by running after construction, `aws` mode behavior is unchanged (**Requirement 2.6** preserves env-var override).

**Requirement 2.5** — `Bookstore.Data/appsettings.json` is empty and, with the factory reading from the startup project, serves no purpose. It will be deleted.

### 5. Local authentication middleware — two defects

**Requirement 3.3.** Neither defect was in the transformation report; both were found while designing.

**Defect C — captive dependency.** `LocalAuthenticationMiddleware` takes `ICustomerService` in its constructor. Middleware is instantiated once for the application lifetime, but `ICustomerService` is registered `InstancePerLifetimeScope` and depends transitively on the scoped `ApplicationDbContext`. Capturing it in a singleton means one `DbContext` shared across all requests for the process lifetime — a concurrency and disposal fault that surfaces under load, not in single-request smoke tests.

Fix: resolve per request via method injection, which ASP.NET Core supports on `Invoke`:

```csharp
public class LocalAuthenticationMiddleware
{
    private readonly RequestDelegate _next;

    public LocalAuthenticationMiddleware(RequestDelegate next) => _next = next;

    public async Task Invoke(HttpContext context, ICustomerService customerService)
    {
        // ... same logic, using the per-request customerService ...
    }
}
```

**Defect D — pipeline order.** The middleware is registered *after* `UseAuthorization()`, so it assigns `context.User` after the authorization middleware has already evaluated the request. It currently works only because the global `AuthorizeFilter` is an MVC filter that runs later, during endpoint execution. That is incidental, and it breaks the moment any endpoint carries `[Authorize]` metadata, which `UseAuthorization` evaluates directly.

Fix: move the registration to *before* `UseAuthentication()`, so the principal exists for the whole auth pipeline:

```csharp
if (app.Configuration["Services:Authentication"] != "aws")
{
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

app.UseAuthentication();
app.UseAuthorization();
```

A further hardening option is to have the middleware issue a real cookie-auth sign-in rather than assigning `context.User` directly. That is deferred: it changes local sign-in semantics and is not required by any acceptance criterion.

### 6. Authorization surface audit

**Requirement 3.4.** The global `AuthorizeFilter` makes auth the default. Verified already carrying `[AllowAnonymous]`: `HomeController`, `SearchController`, `ShoppingCartController`, `WishlistController`, and Admin `ErrorController`.

Remaining controllers to classify:

| Controller | Expected |
|---|---|
| `AuthenticationController` | Must be anonymous — it is the sign-in entry point. **Highest risk**: if it requires auth, sign-in cannot complete and the app is unusable. |
| `AddressController`, `CheckoutController`, `OrdersController`, `ResaleController` | Authenticated. Confirm only. |
| Admin area controllers | Authenticated **and** role-restricted. Confirm `AdminAreaControllerBase` enforces the `Administrators` role rather than relying on the global filter alone, which checks authentication only, not role. |

The Admin case is a genuine risk: the global filter grants access to any authenticated user. If `AdminAreaControllerBase` lacks a role requirement, the admin area is effectively open to every signed-in customer. This must be verified explicitly, not assumed.

### 7. Dead code removal

**Requirements 5.1, 5.4.** The build is clean at 0 warnings, which confirms `using System.Drawing;` resolves — it binds to `System.Drawing.Primitives` in the net10.0 shared framework, which is cross-platform. The Windows-only `System.Drawing.Common` is not referenced anywhere. **There is no Linux risk**, and no imaging package will be added (**Requirement 5.3**).

Removal targets, each verified unused before deletion:

| Item | Reason |
|---|---|
| `using System.Drawing;` and other unused imports in `HttpContextExtensions.cs` | The only method uses cookies and `Guid`. Both projects enable `ImplicitUsings`, so most explicit imports there are redundant. |
| `Helpers/IOwinRequestExtensions.cs` | OWIN abstraction; OWIN is gone. |
| `Areas/Admin/AdminAreaRegistration.cs` | MVC5 area registration; ASP.NET Core uses attribute or convention routing. |
| `Web.config`, `Web.Debug.config`, `Web.Release.config` | MVC5 config plus XDT transforms. `dotnet publish` generates its own `web.config` for the ASP.NET Core Module. Committed copies are stale and misleading. |

Each deletion is followed by a build to confirm nothing referenced it.

### 8. Forwarded headers

**Requirement 5.6.** `UseHttpsRedirection` is active and the app runs behind a load balancer in the ECS deployment. Without forwarded-headers handling, the app sees HTTP internally and issues a redirect the proxy has already satisfied, producing a loop.

```csharp
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownNetworks.Clear();
    options.KnownProxies.Clear();
});
```

`UseForwardedHeaders()` must be the **first** middleware, before `UseHttpsRedirection`. Clearing known networks and proxies is required because the ALB address is not known ahead of time; this is acceptable only because the container is not directly internet-reachable. That constraint will be noted in the code comment so it is not copied into a different topology.

---

## Data Models

No entity shape changes. `ApplicationDbContext` gains one method call; no `DbSet`, key, relationship, or column type is altered. The initial migration is a faithful projection of the existing model, so the schema it produces should match the legacy EF6-created database. Confirming that equivalence against a legacy database, if one is available, is the strongest available check that the migration is correct.

`ConfigurationKeyNotFoundException` is the only new type.

---

## Error Handling

| Condition | Current | Designed |
|---|---|---|
| Missing config setting | `KeyNotFoundException`, no key named | `ConfigurationKeyNotFoundException` naming the key and nearby keys, values never included |
| Missing connection string | `KeyNotFoundException` | Same, with the expected key name in the message |
| Design-time config not found | `FileNotFoundException` on `appsettings.json` | Explicit message naming the key and the `--startup-project` fix |
| SSM unavailable in `aws` mode | Unhandled, fails startup | Left as-is; failing fast at startup is correct for a required dependency |
| Scoped service in singleton middleware | Latent cross-request `DbContext` sharing | Removed via method injection |

Startup-time failure is preferred over per-request failure throughout. The one deliberate exception is SSM: it already fails at startup, which is the desired behavior.

---

## Correctness Properties

Invariants that must hold after every change. These are the properties the test suite and manual validation are designed to confirm, and any one of them failing means the remediation is incomplete.

### Property 1: Local mode requires no AWS

With all five `Services:*` keys set to `local`, startup and every request path SHALL complete with no AWS credentials present and no network call to AWS. This is the property that makes the system testable without cloud access, so it constrains every other change.

**Validates: Requirements 2.4, 3.3**

### Property 2: Configuration key space converges

For any key `K`, a value supplied via `appsettings.json` and the same value supplied via SSM SHALL be retrievable by the identical `GetSetting(K)` call. JSON and SSM SHALL NOT require different key spellings for the same setting.

**Validates: Requirements 2.2, 3.7**

### Property 3: Override precedence is total and uniform

Environment variable beats JSON; SSM `AddSetting` beats both, because it runs after construction. This ordering SHALL hold for every key with no exemptions.

**Validates: Requirements 2.6, 10.3**

### Property 4: Configuration failures are loud and leak-free

A missing key SHALL raise rather than return null or empty, since callers such as `S3FileService` treat returned values as valid input. The resulting message SHALL name the missing key, MAY name sibling keys, and SHALL NOT include any configuration value.

**Validates: Requirements 2.1, 2.3, 10.4**

### Property 5: Seed data is referentially sound and idempotent

Every foreign key in a seeded `Book` SHALL reference a seeded `ReferenceDataItem` of the matching type — `publisherId` in 15–24, `bookTypeId` in 1–3, `genreId` in 8–14, `conditionId` in 4–7. Applying migrations to an empty database SHALL yield exactly 24 reference-data rows and 8 book rows at their declared IDs, and re-applying SHALL NOT duplicate them.

**Validates: Requirements 1.1, 1.5**

### Property 6: Migration is a complete projection of the model

After the initial migration is applied, `dotnet ef migrations has-pending-model-changes` SHALL report no pending changes. The composite `ShoppingCartItem` key, the unique index on `Customer.Sub`, and `Restrict` delete behavior on all `Book`, `Offer`, and `Order` foreign keys SHALL be present in the generated schema, not merely in the model.

**Validates: Requirements 1.2, 1.3, 1.4**

### Property 7: No singleton captures a scoped service

No singleton-lifetime component SHALL hold a reference to a scoped service. Specifically, `ApplicationDbContext` SHALL NOT be reachable from any singleton, so no two concurrent requests share one context.

**Validates: Requirements 3.3, 7.5**

### Property 8: The principal exists before authorization runs

In local mode the principal SHALL be established before `UseAuthorization` executes, so behavior does not depend on whether a given endpoint is guarded by an MVC filter or by endpoint metadata.

**Validates: Requirements 3.3, 3.5**

### Property 9: Deny by default over an audited allow-list

Every route reachable without authentication SHALL carry an explicit `[AllowAnonymous]`, and the sign-in entry point SHALL be among them or sign-in cannot complete. Admin area access SHALL additionally require the `Administrators` role, since the global filter checks identity only and would otherwise admit any signed-in customer.

**Validates: Requirements 3.1, 3.4, 3.6**

### Property 10: No redirect loop behind a proxy

With `X-Forwarded-Proto: https` present, `UseHttpsRedirection` SHALL NOT issue a redirect.

**Validates: Requirements 5.6**

### Property 11: The clean build is the floor

`dotnet build` SHALL report 0 errors and 0 warnings, matching the verified baseline. A new warning is a regression.

**Validates: Requirements 5.2, 8.2**

### Property 12: The app stays Linux-clean

Neither `System.Drawing.Common` nor a replacement imaging package SHALL be added, and no GDI+ type SHALL be referenced.

**Validates: Requirements 5.3, 5.5**

### Property 13: Deletions preserve behavior

Every file and import removed under §7 SHALL be confirmed unreferenced by a successful build, with no functional change.

**Validates: Requirements 5.1, 5.4, 2.5**

## Testing Strategy

**Requirement 8.** The solution has no test project, so the report's instruction to run existing tests was vacuous.

Add `app/Bookstore.Tests` (xUnit) referencing `Bookstore.Data`, `Bookstore.Domain`, and `Bookstore.Web`, registered in `BobsBookstoreClassic.sln`. xUnit is chosen as the default for new .NET projects and needs no justification beyond convention; there is no existing framework to match.

Provider choice for data tests: **SQLite in-memory**, not the EF in-memory provider. The in-memory provider ignores relational semantics — it would not exercise the composite key, unique index, or `Restrict` delete behavior that this migration is supposed to encode. SQLite is relational enough to catch real mapping errors while needing no SQL Server instance in CI.

| Requirement | Coverage |
|---|---|
| 1 (seed) | Assert the model contains 24 `ReferenceDataItem` and 8 `Book` seed entries with expected IDs, and that every seeded FK resolves to a seeded reference row. Asserting on model metadata, not a live database, keeps this fast and provider-independent. |
| 2 (config) | `AppSettings`-section and flattened-key resolution; env-var precedence; missing key throws `ConfigurationKeyNotFoundException` naming the key; message contains no values. |
| 3 (auth) | Unit-test that `LocalAuthenticationMiddleware` builds the expected principal and that `Invoke` resolves `ICustomerService` per call. Full Cognito flow stays manual — it needs a real IdP. |
| 7 (journeys) | Repository queries against SQLite, asserting navigation properties are populated so lazy-loading regressions surface as failures. |

Explicitly manual, with rationale: Cognito redirect flow (external IdP), S3 and Rekognition calls (live AWS), browser asset 404s and client-side validation (**Requirement 6**), and container startup on Linux (**Requirement 5.5**).

### Verification gates

Run after every task:

```
dotnet build BobsBookstoreClassic.sln
```

The bar is 0 errors **and** 0 warnings, matching the verified baseline. Any new warning is a regression.

Run once the test project exists:

```
dotnet test BobsBookstoreClassic.sln
```

---

## Infrastructure Review

**Requirement 9.** `Cdklabs.CdkNag` went 2.35.66 → 3.0.1 alongside `Amazon.CDK.Lib` 2.262.2.

Sequence: `cdk synth` → diff each template against a pre-transformation baseline → explain every difference → triage new cdk-nag findings → update `GlobalSuppressions.cs` and stack-level suppressions if v3 renamed rules or changed the suppression API.

If no pre-transformation baseline exists, one must be produced by synthesizing from the last pre-migration commit before any comparison is meaningful. Diffing against nothing is not a check.

**`cdk deploy` against any shared or production environment is out of scope and requires explicit operator approval** (Requirement 9.5). Template diffing is read-only and safe.

---

## Task Sequencing

Dependency-ordered, since later validation depends on earlier fixes:

1. Config contract (§4) — auth and file services read through it
2. Seed wiring, design-time factory, migration (§1–3) — needs config for the connection string
3. Middleware and pipeline fixes (§5), authorization audit (§6)
4. Dead code removal (§7), forwarded headers (§8)
5. Test project (§Testing)
6. CDK synth and diff (§Infrastructure)
7. Manual validation of auth, assets, and journeys

Steps 1–5 are local and reversible. Step 6 is read-only. Step 7 needs a running environment.

---

## Appendix — Out-of-Scope Observations

Noted while reading the code, deliberately excluded to avoid scope creep:

- `Book.IsLowInStock` is `Quantity > LowBookThreshold`, which reads inverted for a property of that name — it reports *high* stock. This is pre-existing behavior unrelated to the migration. Changing it would alter UI output and belongs in its own change with product input.
- `LocalAuthenticationMiddleware` hardcodes a fixed user GUID and grants the `Administrators` role in local mode. Appropriate for local development, but it means local mode gives full admin access. Worth confirming this middleware can never be enabled in a deployed environment, since `Services:Authentication` is a plain config value.

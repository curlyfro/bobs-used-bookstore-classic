using Amazon.Rekognition;
using Amazon.S3;
using Amazon.SimpleSystemsManagement;
using Amazon.SimpleSystemsManagement.Model;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using BobsBookstoreClassic.Data;
using Bookstore.Common;
using Bookstore.Data;
using Bookstore.Data.FileServices;
using Bookstore.Data.ImageResizeService;
using Bookstore.Data.ImageValidationServices;
using Bookstore.Data.Repositories;
using Bookstore.Domain;
using Bookstore.Domain.Addresses;
using Bookstore.Domain.Books;
using Bookstore.Domain.Carts;
using Bookstore.Domain.Customers;
using Bookstore.Domain.Offers;
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Bookstore.Web.Helpers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using NLog;
using NLog.AWS.Logger;
using NLog.Config;
using NLog.Targets;
using NLog.Web;

using Target = NLog.Targets.Target;

var builder = WebApplication.CreateBuilder(args);

// ──────────────────────────────────────────────────────────────────────────────
// NLog integration
// ──────────────────────────────────────────────────────────────────────────────
builder.Logging.ClearProviders();
builder.Host.UseNLog();
ConfigureNLog(builder.Configuration);

// ──────────────────────────────────────────────────────────────────────────────
// Autofac as DI container
// ──────────────────────────────────────────────────────────────────────────────
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(containerBuilder =>
{
    // Domain services
    containerBuilder.RegisterType<BookService>().As<IBookService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OrderService>().As<IOrderService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ReferenceDataService>().As<IReferenceDataService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OfferService>().As<IOfferService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<CustomerService>().As<ICustomerService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<AddressService>().As<IAddressService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ShoppingCartService>().As<IShoppingCartService>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ImageResizeService>().As<IImageResizeService>().InstancePerLifetimeScope();

    // Repositories
    containerBuilder.RegisterType<CustomerRepository>().As<ICustomerRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<AddressRepository>().As<IAddressRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<BookRepository>().As<IBookRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OfferRepository>().As<IOfferRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<OrderRepository>().As<IOrderRepository>().InstancePerLifetimeScope();
    containerBuilder.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>().InstancePerLifetimeScope();

    // Generic types
    containerBuilder.RegisterGeneric(typeof(PaginatedList<>)).As(typeof(IPaginatedList<>)).InstancePerLifetimeScope();
});

// ──────────────────────────────────────────────────────────────────────────────
// Configuration — load AWS SSM parameters when running in AWS mode
// ──────────────────────────────────────────────────────────────────────────────
var bookstoreConfig = new BookstoreConfiguration(builder.Configuration);
builder.Services.AddSingleton<IBookstoreConfiguration>(bookstoreConfig);
LoadAwsSsmParameters(bookstoreConfig, builder.Configuration);

// ──────────────────────────────────────────────────────────────────────────────
// EF Core DbContext
// ──────────────────────────────────────────────────────────────────────────────
var connectionString = bookstoreConfig.GetConnectionString("BookstoreDatabaseConnection");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(connectionString));

// ──────────────────────────────────────────────────────────────────────────────
// AWS Services (S3, Rekognition) — conditional on configuration
// ──────────────────────────────────────────────────────────────────────────────
if (builder.Configuration["Services:FileService"] == "aws")
{
    builder.Services.AddAWSService<IAmazonS3>();
    builder.Services.AddSingleton<IFileService, S3FileService>();
}
else
{
    var webRootPath = Path.Combine(builder.Environment.ContentRootPath, "wwwroot", "Content");
    builder.Services.AddSingleton<IFileService>(new LocalFileService(webRootPath));
}

if (builder.Configuration["Services:ImageValidationService"] == "aws")
{
    builder.Services.AddAWSService<IAmazonRekognition>();
    builder.Services.AddSingleton<IImageValidationService, RekognitionImageValidationService>();
}
else
{
    builder.Services.AddSingleton<IImageValidationService, LocalImageValidationService>();
}

// ──────────────────────────────────────────────────────────────────────────────
// Authentication — OpenID Connect with AWS Cognito or local middleware
// ──────────────────────────────────────────────────────────────────────────────
if (builder.Configuration["Services:Authentication"] == "aws")
{
    builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
    })
    .AddCookie()
    .AddOpenIdConnect(options =>
    {
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ClientId = bookstoreConfig.GetSetting("Authentication/Cognito/LocalClientId");
        options.MetadataAddress = bookstoreConfig.GetSetting("Authentication/Cognito/MetadataAddress");
        options.SaveTokens = true;
        options.GetClaimsFromUserInfoEndpoint = true;
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Events = new OpenIdConnectEvents
        {
            OnTokenValidated = async context =>
            {
                var customerService = context.HttpContext.RequestServices.GetRequiredService<ICustomerService>();
                var identity = context.Principal?.Identity as System.Security.Claims.ClaimsIdentity;
                if (identity != null)
                {
                    var sub = identity.FindFirst("sub")?.Value ?? identity.FindFirst("nameidentifier")?.Value ?? "";
                    var name = identity.Name ?? "";
                    var givenName = identity.FindFirst("given_name")?.Value ?? "";
                    var familyName = identity.FindFirst("family_name")?.Value ?? "";
                    var dto = new CreateOrUpdateCustomerDto(sub, name, givenName, familyName);
                    await customerService.CreateOrUpdateCustomerAsync(dto);
                }
            }
        };
    });
}
else
{
    // Local authentication — no external IdP
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie();
}

// ──────────────────────────────────────────────────────────────────────────────
// MVC
// ──────────────────────────────────────────────────────────────────────────────
builder.Services.AddControllersWithViews(options =>
{
    // Global authorization filter — all controllers require authentication by default
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.Authorization.AuthorizeFilter());
});

builder.Services.AddHttpContextAccessor();

// ──────────────────────────────────────────────────────────────────────────────
// Forwarded headers — the app runs behind an Application Load Balancer in ECS,
// which terminates TLS. Without this, UseHttpsRedirection sees the internal
// HTTP scheme and redirects a request the ALB has already served over HTTPS,
// producing a redirect loop.
//
// SECURITY: clearing KnownIPNetworks and KnownProxies makes the app accept
// X-Forwarded-* headers from ANY source. That is safe here ONLY because the
// container is not directly internet-reachable — it sits in a private subnet
// behind the ALB, so the only client that can set these headers is the ALB
// itself. Do NOT copy this pattern into a topology where the app can be
// reached directly, as it would allow a caller to spoof the scheme and
// client IP. The ALB address is not known ahead of time, which is why the
// lists are cleared rather than populated.
// ──────────────────────────────────────────────────────────────────────────────
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

    // KnownIPNetworks replaces the obsolete KnownNetworks on net10.0.
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// ──────────────────────────────────────────────────────────────────────────────
// Build the app
// ──────────────────────────────────────────────────────────────────────────────
var app = builder.Build();

// Must be the first middleware: it rewrites the request scheme and remote IP
// from the ALB's X-Forwarded-* headers. Anything that inspects the scheme —
// UseHttpsRedirection and UseHsts below — has to run after this.
app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();

// Local authentication middleware — stands in for Cognito when running locally
// by assigning context.User directly. It MUST run before UseAuthentication and
// UseAuthorization: those middlewares read the principal off the context, so a
// principal assigned after them is never seen by the auth pipeline. Registered
// later, it only appeared to work because the global AuthorizeFilter is an MVC
// filter evaluated during endpoint execution; any endpoint carrying [Authorize]
// metadata is evaluated by UseAuthorization itself and would be denied.
if (app.Configuration["Services:Authentication"] != "aws")
{
    app.UseMiddleware<LocalAuthenticationMiddleware>();
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

// ──────────────────────────────────────────────────────────────────────────────
// Helper: Configure NLog programmatically (mirrors LoggingSetup.cs)
// ──────────────────────────────────────────────────────────────────────────────
static void ConfigureNLog(IConfiguration configuration)
{
    var config = new LoggingConfiguration();

    Target loggingTarget;

    if (configuration["Services:LoggingService"] == "aws")
    {
        loggingTarget = new AWSTarget { LogGroup = Constants.AppName };
    }
    else
    {
        loggingTarget = new NLog.Targets.ConsoleTarget("console") { Layout = "${longdate} ${level:uppercase=true} ${logger} ${message} ${exception:format=tostring}" };
    }

    config.AddTarget("logging", loggingTarget);
    config.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));

    LogManager.Configuration = config;
}

// ──────────────────────────────────────────────────────────────────────────────
// Helper: Load settings from AWS SSM Parameter Store (mirrors ConfigurationSetup.cs)
// ──────────────────────────────────────────────────────────────────────────────
static void LoadAwsSsmParameters(BookstoreConfiguration bookstoreConfig, IConfiguration configuration)
{
    var rootPath = "/" + Constants.AppName;

    const string databasePath = "/Database";
    const string authenticationPath = "/Authentication";
    const string fileServicePath = "/Files";

    if (configuration["Services:Database"] == "aws")
    {
        using var client = new AmazonSimpleSystemsManagementClient();
        var request = new GetParameterRequest { Name = $"{rootPath}{databasePath}/ConnectionStrings/BookstoreDatabaseConnection" };
        var response = client.GetParameterAsync(request).GetAwaiter().GetResult();
        bookstoreConfig.AddConnectionString("BookstoreDatabaseConnection", response.Parameter.Value);
    }

    if (configuration["Services:Authentication"] == "aws")
    {
        using var client = new AmazonSimpleSystemsManagementClient();
        var request = new GetParametersByPathRequest { Path = $"{rootPath}{authenticationPath}/", Recursive = true };
        var response = client.GetParametersByPathAsync(request).GetAwaiter().GetResult();

        foreach (var parameter in response.Parameters)
        {
            bookstoreConfig.AddSetting(parameter.Name.Replace($"{rootPath}/", string.Empty), parameter.Value);
        }
    }

    if (configuration["Services:FileService"] == "aws")
    {
        using var client = new AmazonSimpleSystemsManagementClient();
        var request = new GetParametersByPathRequest { Path = $"{rootPath}{fileServicePath}/", Recursive = true };
        var response = client.GetParametersByPathAsync(request).GetAwaiter().GetResult();

        foreach (var parameter in response.Parameters)
        {
            bookstoreConfig.AddSetting(parameter.Name.Replace($"{rootPath}/", string.Empty), parameter.Value);
        }
    }
}

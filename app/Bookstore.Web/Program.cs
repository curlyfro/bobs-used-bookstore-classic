using Amazon.Rekognition;
using Amazon.S3;
using Autofac;
using Autofac.Extensions.DependencyInjection;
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
using Bookstore.Domain.Orders;
using Bookstore.Domain.ReferenceData;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Logging;
using NLog;
using NLog.Config;
using NLog.Targets;
using Microsoft.Extensions.Configuration;
using NLog.Web;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// NLog: configure before anything else so startup errors are captured
// ---------------------------------------------------------------------------
var nlogConfig = new LoggingConfiguration();
Target loggingTarget;
loggingTarget = new DebuggerTarget("debugger");
nlogConfig.AddTarget(loggingTarget);
nlogConfig.LoggingRules.Add(new LoggingRule("*", NLog.LogLevel.Info, loggingTarget));
LogManager.Configuration = nlogConfig;
builder.Logging.ClearProviders();
builder.Host.UseNLog();

// ---------------------------------------------------------------------------
// Autofac as the DI container
// ---------------------------------------------------------------------------
builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());

// ---------------------------------------------------------------------------
// Services — AddControllersWithViews (replaces MVC + Areas wiring)
// ---------------------------------------------------------------------------
builder.Services.AddControllersWithViews(options =>
{
    // Global error filter (replaces FilterConfig.RegisterGlobalFilters)
    options.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());
});

// ---------------------------------------------------------------------------
// Authentication (replaces AuthenticationConfig.ConfigureAuthentication)
// ---------------------------------------------------------------------------
if (builder.Configuration["Services/Authentication"] == "aws")
{
    builder.Services
        .AddAuthentication(options =>
        {
            options.DefaultScheme          = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        })
        .AddCookie()
        .AddOpenIdConnect(options =>
        {
            options.ClientId         = builder.Configuration["Authentication/Cognito/LocalClientId"];
            options.MetadataAddress  = builder.Configuration["Authentication/Cognito/MetadataAddress"];
            options.ResponseType     = Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectResponseType.Code;
            options.UsePkce          = true;
            options.Scope.Clear();
            options.Scope.Add("openid");
            options.Scope.Add("profile");
            options.UseTokenLifetime = false;
            options.SaveTokens       = true;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                NameClaimType = "cognito:username",
                RoleClaimType = "cognito:groups"
            };
            options.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = ctx =>
                {
                    // preserve redirect URI from the original request
                    var returnUrl = ctx.Request.PathBase + ctx.Request.Path + ctx.Request.QueryString;
                    ctx.ProtocolMessage.RedirectUri = $"{ctx.Request.Scheme}://{ctx.Request.Host}{returnUrl}";
                    return System.Threading.Tasks.Task.CompletedTask;
                },
                OnTokenValidated = async ctx =>
                {
                    var service = ctx.HttpContext.RequestServices.GetRequiredService<ICustomerService>();
                    var identity = (System.Security.Claims.ClaimsIdentity?)ctx.Principal?.Identity;
                    if (identity != null)
                    {
                        var dto = new CreateOrUpdateCustomerDto(
                            identity.FindFirst(c => c.Type == "sub")?.Value ?? string.Empty,
                            identity.Name ?? string.Empty,
                            identity.FindFirst(c => c.Type.Contains("givenname") || c.Type == "given_name")?.Value ?? string.Empty,
                            identity.FindFirst(c => c.Type.Contains("surname")  || c.Type == "family_name")?.Value ?? string.Empty);
                        await service.CreateOrUpdateCustomerAsync(dto);
                    }
                }
            };
        });
}
else
{
    // Local development: cookie-only auth; LocalAuthenticationMiddleware is wired below
    builder.Services
        .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
        .AddCookie();
}

// ---------------------------------------------------------------------------
// Autofac container registrations
// (replaces DependencyInjectionSetup.ConfigureDependencyInjection)
// ---------------------------------------------------------------------------
builder.Host.ConfigureContainer<ContainerBuilder>(container =>
{
    // MVC controllers
    container.RegisterAssemblyTypes(typeof(Program).Assembly)
             .Where(t => t.Name.EndsWith("Controller"))
             .AsSelf();

    // Domain services
    container.RegisterType<BookService>().As<IBookService>();
    container.RegisterType<OrderService>().As<IOrderService>();
    container.RegisterType<ReferenceDataService>().As<IReferenceDataService>();
    container.RegisterType<CustomerService>().As<ICustomerService>();
    container.RegisterType<AddressService>().As<IAddressService>();
    container.RegisterType<ShoppingCartService>().As<IShoppingCartService>();
    container.RegisterType<ImageResizeService>().As<IImageResizeService>();

    // DbContext — connection string read from IConfiguration (appsettings / env vars)
    var connectionString = builder.Configuration.GetConnectionString("BookstoreDatabaseConnection")
                           ?? builder.Configuration["ConnectionStrings/BookstoreDatabaseConnection"]
                           ?? string.Empty;
    container.RegisterType<ApplicationDbContext>()
             .WithParameter("connectionString", connectionString)
             .InstancePerLifetimeScope();

    // Repositories
    container.RegisterType<CustomerRepository>().As<ICustomerRepository>();
    container.RegisterType<AddressRepository>().As<IAddressRepository>();
    container.RegisterType<BookRepository>().As<IBookRepository>();
    container.RegisterType<ShoppingCartRepository>().As<IShoppingCartRepository>();
    container.RegisterType<OrderRepository>().As<IOrderRepository>();
    container.RegisterType<ReferenceDataRepository>().As<IReferenceDataRepository>();

    // Generic paginated list
    container.RegisterGeneric(typeof(PaginatedList<>))
             .As(typeof(IPaginatedList<>))
             .InstancePerLifetimeScope();

    // File service — conditional AWS S3 vs. local
    if (builder.Configuration["Services/FileService"] == "aws")
    {
        container.RegisterType<AmazonS3Client>().As<IAmazonS3>();
        container.RegisterType<S3FileService>().As<IFileService>();
    }
    else
    {
        var webRootPath = System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(
                System.Reflection.Assembly.GetExecutingAssembly().Location) ?? string.Empty,
            "wwwroot", "Content");
        container.RegisterInstance(new LocalFileService(webRootPath)).As<IFileService>();
    }

    // Image validation service — conditional AWS Rekognition vs. local
    if (builder.Configuration["Services/ImageValidationService"] == "aws")
    {
        container.RegisterType<AmazonRekognitionClient>().As<IAmazonRekognition>();
        container.RegisterType<RekognitionImageValidationService>().As<IImageValidationService>();
    }
    else
    {
        container.RegisterType<LocalImageValidationService>().As<IImageValidationService>();
    }
});

// ---------------------------------------------------------------------------
// Build the application
// ---------------------------------------------------------------------------
var app = builder.Build();

// ---------------------------------------------------------------------------
// Exception handling / error pages
// (replaces Application_Error() NLog handler + global HandleErrorAttribute)
// ---------------------------------------------------------------------------
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

// ---------------------------------------------------------------------------
// Standard middleware pipeline
// ---------------------------------------------------------------------------
app.UseHttpsRedirection();
app.UseStaticFiles();          // serves wwwroot (replaces BundleConfig / static scripts & CSS)

app.UseRouting();

// ---------------------------------------------------------------------------
// Authentication & authorisation middleware
// (replaces OWIN UseCookieAuthentication / UseOpenIdConnectAuthentication)
// ---------------------------------------------------------------------------
app.UseAuthentication();
app.UseAuthorization();

// ---------------------------------------------------------------------------
// Routing — Areas + default route
// (replaces AreaRegistration.RegisterAllAreas() + RouteConfig.RegisterRoutes())
// ---------------------------------------------------------------------------
app.MapAreaControllerRoute(
    name:     "AdminArea",
    areaName: "Admin",
    pattern:  "Admin/{controller=Dashboard}/{action=Index}/{id?}");

app.MapControllerRoute(
    name:    "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

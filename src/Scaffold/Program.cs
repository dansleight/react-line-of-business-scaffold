using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Lamar;
using Lamar.Microsoft.DependencyInjection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.FileProviders;
using Microsoft.Identity.Web;
using Microsoft.OpenApi;
using Newtonsoft.Json.Converters;
using Scaffold.Business;
using Scaffold.Business.Models.Config;
using Scaffold.Business.Services.RepoBases;
using Serilog;
using Serilog.AspNetCore;
using Serilog.Events;
using Swashbuckle.AspNetCore.SwaggerUI;
using Swashbuckle.AspNetCore.Annotations;
using Scaffold.Business.Services.Caching;
using Scaffold.Hubs;
using Scaffold.SpaModels;

namespace Scaffold;

public class Program
{
    private static readonly string corsPolicyName = "AllowLocalhost";

    internal static void Main(string[] args)
    {
        LogHelper.UseSerilogBootstrapLogger();
        try
        {
            Log.Logger.Write(LogEventLevel.Information, "Bootstrapping web application");
            WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
            builder.Host.UseSerilogLogging();
            builder.Host.UseLamar(delegate (HostBuilderContext context, ServiceRegistry registry)
            {
                ConfigureContainer(context, registry);
            });
            WebApplication app = builder.Build();
            Log.Logger.Write(LogEventLevel.Information, "Configuring web application");
            Configure(app, builder.Environment, builder.Configuration);
            Log.Logger.Write(LogEventLevel.Information, "Starting web application");
            app.Run();
        }
        catch (Exception ex)
        {
            Log.Logger.Write(LogEventLevel.Fatal, ex, "Application terminated unexpectedly");
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }

    public static void ConfigureContainer(HostBuilderContext context, ServiceRegistry services)
    {
        // Identity with Microsoft EntraID
        // todo: see if I can have a development api key that doesn't require Entra for development
        JwtSecurityTokenHandler.DefaultMapInboundClaims = false;
        services.AddAuthentication("Bearer")
            .AddMicrosoftIdentityWebApi(context.Configuration.GetSection("EntraId"), JwtBearerDefaults.AuthenticationScheme, true)
            .EnableTokenAcquisitionToCallDownstreamApi()
            .AddMicrosoftGraph(context.Configuration.GetSection("DownstreamApi"))
            .AddInMemoryTokenCaches();

        _ = services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, o =>
        {
            JwtBearerEvents currentEvents = o.Events;
            IConfiguration configuration = context.Configuration;

            o.Events = new JwtBearerEvents
            {
                OnChallenge = async context => await currentEvents.OnChallenge(context),
                OnAuthenticationFailed = async context => await currentEvents.OnAuthenticationFailed(context),
                OnForbidden = async context => await currentEvents.OnForbidden(context),
                OnTokenValidated = async context =>
                {
                    if (context.Principal == null)
                    {
                        throw new ArgumentNullException("TokenValidatedContext is null and cannot be.");
                    }
                    await currentEvents.OnTokenValidated(context);
                    bool hasEmail = context.Principal?.Claims.Where(x => x.Type == "email").Any() ?? false;
                    bool hasUpn = context.Principal?.Claims.Where(x => x.Type == "upn").Any() ?? false;

                    List<string> roles = RoleMapping.GetRolesFromClaims(configuration, context.Principal!.Claims);
                    List<Claim> claims = context!.Principal!.Claims.ToList();
                    foreach (string role in roles)
                    {
                        claims.Add(new Claim("http://schemas.microsoft.com/ws/2008/06/identity/claims/role", role));
                    }

                    context.Principal = new ClaimsPrincipal(
                        new ClaimsIdentity(
                            claims: claims,
                            context!.Principal!.Identity!.AuthenticationType,
                            hasEmail ? "email" : hasUpn ? "upn" : "unique_name",
                            "http://schemas.microsoft.com/ws/2008/06/identity/claims/role"));
                },
                OnMessageReceived = async context =>
                {
                    await currentEvents.OnMessageReceived(context);
                    var accessToken = context.Request.Query["access_token"];
                    if (!string.IsNullOrEmpty(accessToken)
                        && context.HttpContext.Request.Path.StartsWithSegments("/hub"))
                    {
                        context.Token = accessToken;
                    }
                }
            };
        });

        services.AddSingleton<IUserIdProvider, NameUserIdProvider>();

        services.AddHttpContextAccessor();
        services.AddSingleton<PersonIdEnricher>();
        services.AddHttpClient(nameof(Services.AvatarService), client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Scaffold/1.0");
        });

        if (IsDevelopmentMode(context.Configuration))
        {
            services.AddCors(options =>
            {
                options.AddPolicy(corsPolicyName, policy =>
                {
                    policy.SetIsOriginAllowed(IsLocalhostOrigin);
                    policy.AllowAnyMethod();
                    policy.AllowAnyHeader();
                });
            });
        }

        services.AddControllers(options =>
            {
                options.Conventions.Add(new RouteTokenTransformerConvention(new SlugifyParameterTransformer()));
            })
            .ConfigureApiBehaviorOptions(options =>
            {
                options.InvalidModelStateResponseFactory = context =>
                    new BadRequestObjectResult(ApiError.FromModelState(context));
            })
            .AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.Converters.Add(new StringEnumConverter());
            });

        services.AddSignalR().AddJsonProtocol(options =>
        {
            options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        services.Configure<AppSettingsBase>(context.Configuration);
        services.Configure<DataAccessSettings>(context.Configuration);

        services.AddSpaStaticFiles(opt => opt.RootPath = "ClientApp/dist");

        if (IsDevelopmentMode(context.Configuration))
        {
            services.AddEndpointsApiExplorer();
            services.AddSwaggerGen(c =>
            {
                c.SwaggerDoc("v1", new OpenApiInfo { Title = "Scaffold API", Version = "v1.0", Description = "Scaffold API Prototype" });
                c.AddJwtBearerSecurity();
                c.IncludeXmlComments(Assembly.GetExecutingAssembly(), true);
                c.CustomOperationIds(e => $"{e.ActionDescriptor.RouteValues["controller"]}_{e.ActionDescriptor.RouteValues["action"]}");
                c.SupportNonNullableReferenceTypes();
                c.UseAllOfToExtendReferenceSchemas();
                c.OperationFilter<AuthorizeOperationFilter>();
                c.EnableAnnotations();
            });
            services.AddSwaggerGenNewtonsoftSupport();
        }

        services.AddMemoryCache();
        services.AddAppCache(context.Configuration.GetRequiredSection("MemoryCache"));
        services.AddLogging();

        services.Scan(s =>
        {
            s.TheCallingAssembly();
            s.Assembly(Assembly.GetExecutingAssembly());
            s.Assembly("Scaffold.Business");

            s.WithDefaultConventions(ServiceLifetime.Scoped);

            s.LookForRegistries();
        });

        // Lamar does not always surface TryAddEnumerable registrations as IEnumerable<IExceptionHandler>.
        services.For<IExceptionHandler>().Use<ApiExceptionHandler>().Singleton();

        services.AddMappedTableBinder([
            Assembly.GetExecutingAssembly(),
            typeof(DapperRepositoryBase).Assembly]);

        services.AddMappedTableChangeHandler(HandleMappedTableChange);
    }

    private static Task HandleMappedTableChange(MappedTableChange change, CancellationToken cancellationToken)
    {
        Log.Debug("Mapped table {Table} ({EntityType}) {Kind}", change.TableName, change.EntityTypeName, change.Kind);
        return Task.CompletedTask;
    }

    public static void Configure(WebApplication app, IWebHostEnvironment env, ConfigurationManager configuration)
    {
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
        });

        app.UseExceptionHandler(_ => { });

        app.UseSerilogRequestLogging(delegate (RequestLoggingOptions options)
        {
            options.EnrichDiagnosticContext = delegate (IDiagnosticContext diagnosticContext, HttpContext httpContext)
            {
                diagnosticContext.Set("Request", new
                {
                    httpContext.Request.ContentType,
                    httpContext.Request.ContentLength
                }, destructureObjects: true);
                diagnosticContext.Set("Response", new
                {
                    httpContext.Response.ContentType,
                    httpContext.Response.ContentLength
                }, destructureObjects: true);
            };
            options.IncludeQueryInRequestPath = true;
            options.GetLevel = delegate (HttpContext context, double _, Exception? ex)
            {
                if (ex != null || context.Response.StatusCode >= 500)
                {
                    return LogEventLevel.Error;
                }

                if (context.Response.StatusCode >= 400)
                {
                    string text = context.Request.Path;
                    if (!text.Contains("profiler/results") && !text.Contains("favicon.ico"))
                    {
                        return LogEventLevel.Warning;
                    }
                }

                return LogEventLevel.Verbose;
            };
        });

        if (IsDevelopmentMode(configuration))
        {
            app.UseCors(corsPolicyName);
            app.UseSwagger();
            app.UseSwaggerUI(options =>
            {
                options.DocumentTitle = "Scaffold API";
                options.EnableTryItOutByDefault();
                options.EnablePersistAuthorization();
                options.DocExpansion(DocExpansion.List);
                options.InjectJavascript("/swagger-custom.js");
            });
        }

        app.UseMiddleware<NormalizeAuthorizationHeaderMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(Path.Combine(app.Environment.ContentRootPath, "ClientApp/dist")),
            RequestPath = "/static"
        });

        // This not is mostly pointless, because our environment is set up to run the API and the SPA separately during development
        // If you are running them both during development, the Node.JS process doesn't stop with the debug session, you'll have to kill it yourself
        app.UseWhen(r => r != null && r.Request != null && r.Request.Path != null && r.Request.Path.Value != null
            && !r.Request.Path.Value.StartsWith("/api")
            && !r.Request.Path.Value.StartsWith("/hub"), builder =>
        {
            builder.UseSpaStaticFiles();
            builder.UseSpa(spa =>
            {
                spa.Options.SourcePath = "ClientApp";
            });
        });

        app.MapHub<NotificationsHub>("/hub/notifications").RequireAuthorization();

        app.MapControllers();

    }

    private static bool IsDevelopmentMode(IConfiguration configuration) =>
        configuration.GetValue<ApplicationMode>("ApplicationMode") == ApplicationMode.Development;

    private static bool IsLocalhostOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out Uri? uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;
        return uri.Host is "localhost" or "127.0.0.1" or "::1";
    }

}

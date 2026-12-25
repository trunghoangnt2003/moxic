using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using Minio;
using Moxic.Api.Endpoints;
using Moxic.Core.Interfaces;
using Moxic.Infrastructure.Data;
using Moxic.Infrastructure.Services;
using Moxic.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// Database - KhuyÃªn dÃ¹ng thÃªm .UseSnakeCaseNamingConvention() náº¿u cháº¡y Postgres trÃªn Linux
AppContext.SetSwitch("Npgsql.EnableDateTimeUtcConversion", true);

builder.Services.AddDbContext<MoxicDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

// Identity
builder.Services.AddDefaultIdentity<IdentityUser>(options =>
{
    options.SignIn.RequireConfirmedAccount = false;
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 8;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = false;
    options.Password.RequireLowercase = false;
    options.User.RequireUniqueEmail = true;
})
.AddRoles<IdentityRole>()
.AddEntityFrameworkStores<MoxicDbContext>();

// --- Cáº¤U HÃŒNH COOKIE CHUáº¨N Äá»‚ Sá»¬ Dá»¤NG CHÃ‰O Cá»”NG (CORS / DOCKER) ---
builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Identity/Account/Login";
    options.AccessDeniedPath = "/Identity/Account/AccessDenied";
    
    // Báº¯t buá»™c cáº¥u hÃ¬nh nÃ y Ä‘á»ƒ cookie cÃ³ thá»ƒ bay qua bay láº¡i giá»¯a port 3001/3002 vÃ  port 8080 trÃªn IP Public
    options.Cookie.SameSite = SameSiteMode.Lax; 
    // Admin cookie only ever travels over HTTPS in production (TLS ends at Caddy; forwarded headers make the request HTTPS).
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true; 
    options.Cookie.Name = "MoxicAuthCookie";

    options.Events.OnRedirectToLogin = context =>
    {
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.StatusCode = 401;
            return Task.CompletedTask;
        }
        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    };
});

// Customer (storefront) cookie scheme — separate from the admin Identity.Application cookie.
// AddAuthentication() without a scheme argument keeps Identity.Application as the default.
builder.Services.AddAuthentication()
    .AddCookie(CustomerAuthRules.Scheme, options =>
    {
        options.Cookie.Name = CustomerAuthRules.CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = CustomerAuthRules.ValidatePrincipalAsync;
    });
builder.Services.AddScoped<CustomerOtpService>();

// Lucky-spin cases + loyalty points
builder.Services.AddMemoryCache();
// Short-lived server cache for the public catalog (evicted on any admin/catalog write — see middleware below).
builder.Services.AddOutputCache(o =>
{
    o.SizeLimit = 32 * 1024 * 1024;
    o.AddPolicy("catalog", b => b.Expire(TimeSpan.FromSeconds(60)).SetVaryByQuery("*").SetVaryByHeader("Accept-Language").Tag("games"));
});
builder.Services.AddScoped<PointsService>();
builder.Services.AddScoped<RewardShopService>();
// Live chat (web <-> Telegram)
builder.Services.AddHttpClient(TelegramBot.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<TelegramBot>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddScoped<TelegramOrderNotifier>();
builder.Services.AddScoped<OrderStatusService>();
builder.Services.AddScoped<BankPaymentService>();
builder.Services.AddScoped<SpinCodeShopService>();
builder.Services.AddScoped<IShareEvents, ShareNotifier>();
builder.Services.AddScoped<ShareRoomService>();
builder.Services.AddHostedService<ShareMaintenanceService>();
builder.Services.AddScoped<LeaderboardService>();
builder.Services.AddScoped<GuessGameService>();
// SEO for search engines + AI assistants
builder.Services.AddScoped<SeoContentService>();
builder.Services.AddSingleton<IndexNowService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<IndexNowService>());
builder.Services.AddHostedService<LeaderboardAwardJob>();
builder.Services.AddHostedService<TelegramChatPoller>();
builder.Services.AddHostedService<TelegramChatCleanup>();
builder.Services.AddScoped<CouponService>();
builder.Services.AddScoped<RentalService>();
builder.Services.AddScoped<CommunityService>();
builder.Services.AddScoped<NotificationService>();
builder.Services.AddScoped<PushService>();
builder.Services.AddHttpClient(PriceTrackerService.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(20));
builder.Services.AddScoped<PriceTrackerService>();
builder.Services.AddHttpClient(Moxic.Api.Services.Catalog.XboxBrowseClient.HttpClientName, c =>
{
    c.Timeout = TimeSpan.FromSeconds(30);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; MoxicCatalog/1.0)");
});
builder.Services.AddSingleton<Moxic.Api.Services.Catalog.XboxBrowseClient>();
builder.Services.AddSingleton<Moxic.Api.Services.Catalog.CatalogCrawlJob>();
builder.Services.AddSingleton<Moxic.Api.Services.Catalog.CatalogPublishJob>();
builder.Services.AddScoped<Moxic.Api.Services.Catalog.CatalogImportService>();
builder.Services.AddHostedService<PriceTrackerJob>();
builder.Services.AddHostedService<RentalMaintenanceService>();
builder.Services.AddSingleton<SpinUserRateLimiter>();

// MinIO
builder.Services.Configure<MinioSettings>(builder.Configuration.GetSection("Minio"));
builder.Services.AddSingleton<IMinioClient>(sp =>
{
    var settings = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MinioSettings>>().Value;
    return new MinioClient()
        .WithEndpoint(settings.Endpoint)
        .WithCredentials(settings.AccessKey, settings.SecretKey)
        .WithSSL(settings.WithSSL)
        .Build();
});
builder.Services.AddScoped<IMinioService, MinioService>();

// Data Protection
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, ".keys")));

// CORS
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        var origins = builder.Configuration.GetValue<string>("Cors:Origins");
        if (!string.IsNullOrEmpty(origins))
        {
            policy.WithOrigins(origins.Split(',').Select(o => o.Trim()).ToArray())
                  .AllowAnyMethod()
                  .AllowAnyHeader()
                  .AllowCredentials(); // Báº¯t buá»™c pháº£i cÃ³ Ä‘á»ƒ cho phÃ©p nháº­n/gá»­i kÃ¨m Cookie
        }
        else
        {
            policy.AllowAnyOrigin()
                  .AllowAnyMethod()
                  .AllowAnyHeader();
        }
    });
});

// Email & Background Services
builder.Services.Configure<SmtpSettings>(builder.Configuration.GetSection("Smtp"));
builder.Services.AddScoped<IEmailService, EmailService>();
builder.Services.AddSingleton<IBackgroundEmailQueue, BackgroundEmailQueue>();
builder.Services.AddHostedService<EmailProcessingService>();
builder.Services.AddHostedService<PaymentTimeoutService>();

// Controllers + Razor Pages
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
builder.Services.AddRazorPages();

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "JWT Authorization header using the Bearer scheme."
    });
    options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
    {
        [new OpenApiSecuritySchemeReference("bearer", document)] = []
    });
});

// Rate limiting (lucky-spin public endpoint: 10 req / minute / IP, 429 on rejection)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(LuckySpinRules.RateLimitPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            LuckySpinRules.GetClientIp(ctx),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    // Customer auth endpoints (register/login/verify/resend/forgot/reset) + admin login: 10 req / minute / IP
    options.AddPolicy(CustomerAuthRules.RateLimitPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            LuckySpinRules.GetClientIp(ctx),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
    // Coupon validate / claim / order creation: 20 req / minute / IP (anti-enumeration)
    options.AddPolicy(CouponRules.RateLimitPolicy, ctx =>
        RateLimitPartition.GetFixedWindowLimiter(
            LuckySpinRules.GetClientIp(ctx),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

var app = builder.Build();

// KÃ­ch hoáº¡t Swagger UI
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "Moxic API v1");
    });
}

// Request language (vi/en) for localized catalog fields; set before anything reads it.
app.Use(async (ctx, next) => { Moxic.Api.Services.RequestLanguage.Set(ctx); await next(); });
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
// Any successful write by admins (or a new review) invalidates the cached catalog.
app.Use(async (ctx, next) =>
{
    await next();
    var m = ctx.Request.Method;
    if (m != "GET" && m != "HEAD" && m != "OPTIONS" && ctx.Response.StatusCode < 400
        && (ctx.Request.Path.StartsWithSegments("/api/admin") || ctx.Request.Path.StartsWithSegments("/api/games")))
    {
        var store = ctx.RequestServices.GetRequiredService<Microsoft.AspNetCore.OutputCaching.IOutputCacheStore>();
        await store.EvictByTagAsync("games", CancellationToken.None);
        // Fresh SEO pages, and tell Bing/IndexNow about changed games right away.
        if (ctx.Request.Path.StartsWithSegments("/api/admin/games"))
        {
            ctx.RequestServices.GetRequiredService<SeoContentService>().Invalidate();
            var indexNow = ctx.RequestServices.GetRequiredService<IndexNowService>();
            var seg = ctx.Request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (seg.Length >= 4 && Guid.TryParse(seg[3], out var gid)) indexNow.Enqueue($"/games/{gid}");
            indexNow.Enqueue("/bang-gia-xbox", "/games");
        }
    }
});
// Browsers may reuse the public catalog briefly (instant repeat visits and back/forward; stale data is shown
// while a fresh copy loads) and must keep the two languages apart.
var publicCatalog = new System.Text.RegularExpressions.Regex(@"^/api/games(/featured|/facets|/[0-9a-fA-F-]{36})?/?$", System.Text.RegularExpressions.RegexOptions.Compiled);
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (HttpMethods.IsGet(ctx.Request.Method) && (publicCatalog.IsMatch(path) || path.StartsWith("/api/seo/")))
    {
        ctx.Response.OnStarting(() =>
        {
            if (ctx.Response.StatusCode == StatusCodes.Status200OK)
            {
                ctx.Response.Headers.Append("Vary", "Accept-Language");
                if (publicCatalog.IsMatch(path))
                    ctx.Response.Headers.CacheControl = "public, max-age=30, stale-while-revalidate=300";
            }
            return Task.CompletedTask;
        });
    }
    await next();
});
app.UseOutputCache();
app.MapControllers();
app.MapRazorPages();

// Endpoint Auth Login
app.MapPost("/api/auth/login", async (SignInManager<IdentityUser> signInManager, UserManager<IdentityUser> userManager, LoginRequest req) =>
{
    // Admin SPA only: reject non-Admin users (e.g. customers) BEFORE any cookie is issued.
    var user = string.IsNullOrWhiteSpace(req.Email) ? null : await userManager.FindByEmailAsync(req.Email.Trim());
    if (user == null || !await userManager.IsInRoleAsync(user, CustomerAuthRules.AdminRole))
        return Results.Unauthorized();

    var result = await signInManager.PasswordSignInAsync(user, req.Password, isPersistent: true, lockoutOnFailure: false);
    if (result.Succeeded) return Results.Ok();
    return Results.Unauthorized();
})
.RequireRateLimiting(CustomerAuthRules.RateLimitPolicy);

// Database Initialization (EnsureCreated & Seed Data)
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var dbContext = services.GetRequiredService<MoxicDbContext>();

    try
    {
        // Sá»­ dá»¥ng duy nháº¥t EnsureCreatedAsync cho gá»n nháº¹ Ä‘á»‘i vá»›i Code-First khÃ´ng cáº§n Migration lá»‹ch sá»­
        await dbContext.Database.EnsureCreatedAsync();
        // Ensure GameReviews table exists (for existing databases where EnsureCreated is no-op)
        await dbContext.Database.ExecuteSqlRawAsync(@"
            CREATE TABLE IF NOT EXISTS ""GameReviews"" (
                ""Id"" uuid NOT NULL,
                ""GameId"" uuid NOT NULL,
                ""UserName"" text NOT NULL,
                ""AvatarUrl"" text NULL,
                ""Rating"" integer NOT NULL,
                ""Content"" text NOT NULL,
                ""CreatedAt"" timestamp with time zone NOT NULL,
                CONSTRAINT ""PK_GameReviews"" PRIMARY KEY (""Id""),
                CONSTRAINT ""FK_GameReviews_Games_GameId"" FOREIGN KEY (""GameId"") REFERENCES ""Games""(""Id"") ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS ""IX_GameReviews_GameId"" ON ""GameReviews"" (""GameId"");
        ");
        await CatalogSchemaBootstrap.EnsureAsync(dbContext);
        await LuckySpinSchemaBootstrap.EnsureAsync(dbContext);
        await CustomerAccountSchemaBootstrap.EnsureAsync(dbContext);
        await LuckySpinCasesSchemaBootstrap.EnsureAsync(dbContext);
        await CouponSchemaBootstrap.EnsureAsync(dbContext);
        await ShareRoomSchemaBootstrap.EnsureAsync(dbContext);
        await XboxCatalogSchemaBootstrap.EnsureAsync(dbContext);
        await AnnouncementSchemaBootstrap.EnsureAsync(dbContext);
        await WishlistSchemaBootstrap.EnsureAsync(dbContext);
        await RentalSchemaBootstrap.EnsureAsync(dbContext);
        await PriceTrackingSchemaBootstrap.EnsureAsync(dbContext);
        await CommunitySchemaBootstrap.EnsureAsync(dbContext);
        await ShoppingSchemaBootstrap.EnsureAsync(dbContext);
        
        // Khá»Ÿi táº¡o Role Admin
        var roleManager = services.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roleManager.RoleExistsAsync("Admin"))
        {
            await roleManager.CreateAsync(new IdentityRole("Admin"));
        }
        // Storefront customer role
        if (!await roleManager.RoleExistsAsync(CustomerAuthRules.CustomerRole))
        {
            await roleManager.CreateAsync(new IdentityRole(CustomerAuthRules.CustomerRole));
        }

        // Khá»Ÿi táº¡o User Admin máº·c Ä‘á»‹nh
        var userManager = services.GetRequiredService<UserManager<IdentityUser>>();
        // The first admin's password comes from Admin:InitialPassword (env Admin__InitialPassword); only local development
        // falls back to the old default. In production nothing is created without it.
        var adminEmail = app.Configuration["Admin:Email"] ?? "admin@moxic.com";
        const string devDefaultPassword = "Admin@123";
        var initialPassword = app.Configuration["Admin:InitialPassword"] is { Length: > 0 } p ? p
            : app.Environment.IsDevelopment() ? devDefaultPassword : null;
        var existingAdmin = await userManager.FindByEmailAsync(adminEmail);
        if (existingAdmin == null && initialPassword != null)
        {
            var admin = new IdentityUser { UserName = adminEmail, Email = adminEmail };
            var result = await userManager.CreateAsync(admin, initialPassword);
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(admin, "Admin");
            }
        }
        else if (existingAdmin != null && !app.Environment.IsDevelopment() && await userManager.CheckPasswordAsync(existingAdmin, devDefaultPassword))
        {
            app.Logger.LogCritical("SECURITY: admin account {Email} still uses the published default password — change it now", adminEmail);
        }

        // Seed cÃ¡c dá»¯ liá»‡u nghiá»‡p vá»¥
        await GenreTagSeeder.SeedAsync(dbContext);
        await GameSeeder.SeedAsync(dbContext);
        await GameReviewSeeder.SeedAsync(dbContext);
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "CÃ³ lá»—i xáº£y ra trong quÃ¡ trÃ¬nh khá»Ÿi táº¡o Database.");
    }
}

app.MapGameEndpoints();
app.Run();

public record LoginRequest(string Email, string Password);


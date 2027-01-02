using System.Security.Claims;
using System.Threading.RateLimiting;
using Hangfire;
using Hangfire.MemoryStorage;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.IdentityModel.Tokens;
using Splitter.Api.Ai;
using Splitter.Api.Convex;
using Splitter.Api.Jobs;

var builder = WebApplication.CreateBuilder(args);

// One-time setup: dotnet run -- setup-foundry-agent
// Run it again after changing the chatbot's instructions or tools.
if (args.Contains("setup-foundry-agent"))
{
    var published = await new FoundryAgentClient(builder.Configuration)
        .PublishAgentAsync(ChatbotService.Instructions, ChatbotService.ToolDefinitions);
    Console.WriteLine($"Published {published}");
    return;
}

var configuredIssuer = builder.Configuration["Clerk:Issuer"];
var clerkIssuer = NormalizeIssuer(
    string.IsNullOrWhiteSpace(configuredIssuer)
        ? Environment.GetEnvironmentVariable("CLERK_JWT_ISSUER_DOMAIN") ?? string.Empty
        : configuredIssuer);

builder.Services.AddControllers();
builder.Services.AddHttpContextAccessor();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyHeader()
            .AllowAnyMethod()
            .SetIsOriginAllowed(_ => true)
            .AllowCredentials();
    });
});

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = clerkIssuer;
        options.RequireHttpsMetadata = clerkIssuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = !string.IsNullOrWhiteSpace(clerkIssuer),
            ValidIssuer = clerkIssuer,
            ValidateAudience = false,
            ValidateLifetime = true,
            NameClaimType = "sub",
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddHttpClient<IConvexClient, ConvexClient>();
builder.Services.AddHttpClient<OllamaClient>();
builder.Services.AddHttpClient<QdrantClient>();
builder.Services.AddHttpClient<GroqClient>();
builder.Services.AddSingleton<FoundryAgentClient>();
builder.Services.AddScoped<ChatbotService>();
builder.Services.AddTransient<EmbeddingJobs>();
builder.Services.AddTransient<EmailJobs>();
builder.Services.AddTransient<ExportJobs>();

builder.Services.AddHangfire(config => config.UseMemoryStorage());
builder.Services.AddHangfireServer();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                Math.Ceiling(retryAfter.TotalSeconds).ToString();
        }

        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Too many requests. Please wait and try again." },
            cancellationToken);
    };

    options.AddPolicy("chat", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            RateLimitUser(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    options.AddPolicy("export", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            RateLimitUser(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromHours(1),
                QueueLimit = 0,
            }));
});

var app = builder.Build();

app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.MapControllers();

app.Lifetime.ApplicationStarted.Register(() =>
{
    RecurringJob.AddOrUpdate<EmailJobs>(
        "payment-reminders",
        job => job.SendPaymentRemindersAsync(),
        Cron.Daily(10));
    RecurringJob.AddOrUpdate<EmailJobs>(
        "spending-insights",
        job => job.SendSpendingInsightsAsync(),
        Cron.Daily(10));
    RecurringJob.AddOrUpdate<EmbeddingJobs>(
        "reindex-embeddings",
        job => job.ReindexAsync(CancellationToken.None),
        Cron.Daily(3));
    if (app.Configuration.GetValue("Rag:ReindexOnStartup", false))
    {
        BackgroundJob.Enqueue<EmbeddingJobs>(job => job.ReindexAsync(CancellationToken.None));
    }
});

app.Run();

static string RateLimitUser(HttpContext httpContext)
{
    var user = httpContext.User;
    return user.FindFirst("sub")?.Value
        ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
        ?? user.Identity?.Name
        ?? "anonymous";
}

static string NormalizeIssuer(string issuer)
{
    if (string.IsNullOrWhiteSpace(issuer))
    {
        return issuer;
    }

    return issuer.StartsWith("http", StringComparison.OrdinalIgnoreCase)
        ? issuer.TrimEnd('/')
        : $"https://{issuer.Trim().TrimEnd('/')}";
}

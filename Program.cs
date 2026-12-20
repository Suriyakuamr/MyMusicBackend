using Microsoft.EntityFrameworkCore;
using MusicPlatform.API.Data;
using MusicPlatform.API.Services;
using MusicPlatform.API.Services.Auth;
using MusicPlatform.API.Services.Import;
using MusicPlatform.API.Services.Providers;
using System;
using System.Text.Json.Serialization;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddMemoryCache();
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Configure EF Core with MSSQL
builder.Services.AddDbContext<MusicDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        sqlOptions => sqlOptions.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(10), errorNumbersToAdd: null)));

// Configure R2 Storage Service
builder.Services.AddScoped<IR2StorageService, R2StorageService>();

// Configure HTTP clients for compliant discovery and authorized audio providers
builder.Services.AddHttpClient("DiscoveryClient", client =>
{
    client.Timeout = TimeSpan.FromSeconds(20);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MyMusicPlatform-MetadataAssistant/1.0");
});

builder.Services.AddHttpClient("AuthorizedAudioClient", client =>
{
    client.Timeout = TimeSpan.FromMinutes(5);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("MyMusicPlatform-ImportWorker/1.0");
});

// Configure Admin Authentication & Authorization
builder.Services.AddSingleton<IAdminTokenService, AdminTokenService>();
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = AdminAuthOptions.SchemeName;
    options.DefaultChallengeScheme = AdminAuthOptions.SchemeName;
})
.AddScheme<AdminAuthOptions, AdminApiKeyAuthenticationHandler>(AdminAuthOptions.SchemeName, _ => { });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("AdminOnly", policy =>
        policy.RequireAuthenticatedUser().RequireRole("Admin"));
});

// Configure AI Music Import Assistant services & background worker
builder.Services.AddScoped<IDuplicateDetectionService, DuplicateDetectionService>();
builder.Services.AddScoped<IAiMetadataEnrichmentService, AiMetadataEnrichmentService>();
builder.Services.AddScoped<IMusicDiscoveryService, MusicDiscoveryService>();
builder.Services.AddScoped<IAiImportChatbotService, AiImportChatbotService>();

builder.Services.AddScoped<LocalAuthorizedCatalogProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider>(sp => sp.GetRequiredService<LocalAuthorizedCatalogProvider>());
builder.Services.AddScoped<IAuthorizedAudioProvider>(sp => sp.GetRequiredService<LocalAuthorizedCatalogProvider>());
builder.Services.AddScoped<IMusicDiscoveryProvider, AudiusDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, YouTubeDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, InternetArchiveAudioDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, ITunesSearchDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, MusicBrainzDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, MassTamilanReferenceDiscoveryProvider>();
builder.Services.AddScoped<IMusicDiscoveryProvider, ConfigurableFeedDiscoveryProvider>();

builder.Services.AddSingleton<IImportQueueService, ImportQueueService>();
builder.Services.AddHostedService<AudioImportWorker>();

// Configure CORS
var allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>()
                     ?? new[] { "http://localhost:3000" };

builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowFrontend", policy =>
    {
        policy.WithOrigins(allowedOrigins)
              .SetIsOriginAllowedToAllowWildcardSubdomains()
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials();
    });
});

var app = builder.Build();

// Apply pending EF Core migrations safely on startup for relational databases
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<MusicDbContext>();
        if (db.Database.IsRelational())
        {
            db.Database.Migrate();
        }
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "An error occurred while applying database migrations on startup.");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors("AllowFrontend");

app.UseHttpsRedirection();

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

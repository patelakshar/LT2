using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using PdfSolverMvc.Data;
using PdfSolverMvc.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(options =>
{
    options.SingleLine = true;
    options.TimestampFormat = "HH:mm:ss ";
});

builder.Services.AddControllersWithViews();

// Allow large multi-hundred-page PDF uploads (up to 256 MB) and long extraction requests
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 268_435_456;
});

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 268_435_456;
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
    options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(2);
});

// Support reverse proxies (Render, Fly.io, Railway, Azure) terminating HTTPS
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Data Source=pdfsolver.db";

// Ensure SQLite parent directory exists (important for mounted volumes like /data/pdfsolver.db)
var sqliteBuilder = new SqliteConnectionStringBuilder(connectionString);
if (!string.IsNullOrWhiteSpace(sqliteBuilder.DataSource) && sqliteBuilder.DataSource != ":memory:")
{
    var dbFullPath = Path.IsPathRooted(sqliteBuilder.DataSource)
        ? sqliteBuilder.DataSource
        : Path.Combine(builder.Environment.ContentRootPath, sqliteBuilder.DataSource);
    var dbDir = Path.GetDirectoryName(dbFullPath);
    if (!string.IsNullOrWhiteSpace(dbDir))
    {
        Directory.CreateDirectory(dbDir);
    }
    sqliteBuilder.DataSource = dbFullPath;
    connectionString = sqliteBuilder.ToString();
}

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite(connectionString));

builder.Services.AddSingleton<OpenCvVerificationService>();
builder.Services.AddSingleton<RustWorkerService>();
builder.Services.AddSingleton<PopplerService>();
builder.Services.AddSingleton<JavaPdfBoxService>();
builder.Services.AddSingleton<TabulaJavaService>();
builder.Services.AddSingleton<PythonWorkerService>();
builder.Services.AddSingleton<TesseractService>();
builder.Services.AddSingleton<IPaddleLocalService, PaddleLocalService>();
builder.Services.AddHttpClient<IGeminiService, GeminiService>();
builder.Services.AddScoped<IPdfExtractionService, PdfExtractionService>();
builder.Services.AddSingleton<ExtractionProgressTracker>();
builder.Services.AddScoped<ExcelExportService>();
builder.Services.AddScoped<CsvExportService>();
builder.Services.AddScoped<ExportService>();
builder.Services.AddScoped<CorrectionMemoryService>();
builder.Services.AddScoped<VendorTemplateService>();
builder.Services.AddScoped<ToolRoutingRuleService>();
builder.Services.AddScoped<AiRuleLearnerService>();
builder.Services.AddScoped<SmartMemoryService>();

var app = builder.Build();

// Ensure SQLite database and upload directory exist
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // Ensure schema columns added in updates exist even if DB already existed
    try
    {
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""PdfDocuments"" ADD COLUMN ""Mode"" INTEGER NOT NULL DEFAULT 2;
        ");
    }
    catch { /* Column may already exist */ }

    try
    {
        db.Database.ExecuteSqlRaw(@"
            ALTER TABLE ""PdfDocuments"" ADD COLUMN ""ActiveGeminiModel"" TEXT NULL;
        ");
    }
    catch { /* Column may already exist */ }

    var tokenColumns = new[]
    {
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"ModelUsed\" TEXT NOT NULL DEFAULT 'Local (PdfPig)';",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"InputTokens\" INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"OutputTokens\" INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"ThinkingTokens\" INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"TotalTokens\" INTEGER NOT NULL DEFAULT 0;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"LayoutProfile\" TEXT NULL;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"StructuralConfidence\" REAL NULL;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"MemoryAuditJson\" TEXT NULL;",
        "ALTER TABLE \"PdfDocuments\" ADD COLUMN \"PendingSuggestionsJson\" TEXT NULL;"
    };
    foreach (var alterSql in tokenColumns)
    {
        try
        {
            db.Database.ExecuteSqlRaw(alterSql);
        }
        catch { /* Column may already exist */ }
    }

    CorrectionMemoryService.EnsureSchemaAndSeed(db);
    VendorTemplateService.EnsureSchema(db);
    ToolRoutingRuleService.EnsureSchemaAndSeed(db);
}

var configuredUploadFolder = app.Configuration["Storage:UploadFolder"] ?? "UploadedPdfs";
var uploadFolder = Path.IsPathRooted(configuredUploadFolder)
    ? configuredUploadFolder
    : Path.Combine(app.Environment.ContentRootPath, configuredUploadFolder);
Directory.CreateDirectory(uploadFolder);

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Pdf/Error");
    app.UseHsts();
}
else
{
    app.UseHttpsRedirection();
}

app.UseStaticFiles();

app.UseRouting();

app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Pdf}/{action=Upload}/{id?}");

app.Run();

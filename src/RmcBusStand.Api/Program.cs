using Microsoft.AspNetCore.ResponseCompression;
using RmcBusStand.Api.Admin;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Auth;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Infrastructure;
using RmcBusStand.Api.Passes;
using Serilog;
using Serilog.Formatting.Compact;
using RmcBusStand.Api.Sync;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, logger) =>
{
    logger.ReadFrom.Configuration(context.Configuration).Enrich.FromLogContext();
    // Tests keep a quiet console; every real environment logs compact JSON.
    if (!context.HostingEnvironment.IsEnvironment("Testing"))
        logger.WriteTo.Console(new RenderedCompactJsonFormatter());
});

builder.Services.AddControllers();
// JSON answers (the sync pull above all) are gzip/brotli-compressed for clients that accept it.
// HTTPS included: the API authenticates with bearer tokens, not cookies, and the token-bearing
// /api/auth answers are left uncompressed (see below).
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/problem+json", "text/csv"]);
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = System.IO.Compression.CompressionLevel.Fastest);
builder.Services.AddBusStandErrors();
builder.Services.AddBusStandHealth();
builder.Services.AddBusStandForwardedHeaders(builder.Configuration);
builder.Services.AddBusStandCors(builder.Configuration);
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddDbContext<AppDbContext>(options =>
    AppDbContext.Configure(options, builder.Configuration.GetConnectionString("Default")));

builder.Services.AddBusStandAuth(builder.Configuration);
builder.Services.AddScoped<AuditWriter>();
builder.Services.AddScoped<SummaryUpdater>();
builder.Services.Configure<EntryOptions>(builder.Configuration.GetSection(EntryOptions.Section));
builder.Services.AddScoped<EntryWriter>();
builder.Services.AddScoped<PassWriter>();
builder.Services.AddScoped<MasterWriter>();
builder.Services.AddScoped<PushProcessor>();
builder.Services.AddScoped<PullQuery>();
builder.Services.AddScoped<MasterAdmin>();
builder.Services.AddScoped<PassAdmin>();
builder.Services.AddScoped<ShiftSummaryQuery>();
builder.Services.AddScoped<DashboardQuery>();
builder.Services.AddScoped<PassExport>();
builder.Services.AddScoped<DepositService>();
builder.Services.AddScoped<RmcBusStand.Api.Fees.FeeService>();

var app = builder.Build();

app.UseBusStandForwardedHeaders(app.Configuration);
app.UseWhen(
    context => !context.Request.Path.StartsWithSegments("/api/auth"),
    branch => branch.UseResponseCompression());
// Before auth so even 401 responses carry the CORS header and the browser can read them.
app.UseBusStandCors(app.Configuration);
app.UseExceptionHandler();
// Empty error responses (unknown route, wrong method) become problem responses with a code.
app.UseStatusCodePages();
app.UseSerilogRequestLogging();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapBusStandHealth();

app.Run();

public partial class Program { }

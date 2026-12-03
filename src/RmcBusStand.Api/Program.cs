using RmcBusStand.Api.Admin;
using RmcBusStand.Api.Audit;
using RmcBusStand.Api.Auth;
using RmcBusStand.Api.Data;
using RmcBusStand.Api.Domain;
using RmcBusStand.Api.Entries;
using RmcBusStand.Api.Sync;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddDbContext<AppDbContext>(options =>
    AppDbContext.Configure(options, builder.Configuration.GetConnectionString("Default")));

builder.Services.AddBusStandAuth(builder.Configuration);
builder.Services.AddScoped<AuditWriter>();
builder.Services.AddScoped<SummaryUpdater>();
builder.Services.AddScoped<EntryWriter>();
builder.Services.AddScoped<MasterWriter>();
builder.Services.AddScoped<PushProcessor>();
builder.Services.AddScoped<PullQuery>();
builder.Services.AddScoped<MasterAdmin>();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();

public partial class Program { }

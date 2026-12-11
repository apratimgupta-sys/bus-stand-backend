using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RmcBusStand.Api.Domain;

namespace RmcBusStand.Api.Tests.Infrastructure;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private readonly string _connectionString;
    private readonly bool _ticketEntries;

    public FakeClock Clock { get; } = new();

    public ApiFactory(string connectionString, bool ticketEntries = true)
    {
        _connectionString = connectionString;
        _ticketEntries = ticketEntries;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", _connectionString);
        builder.UseSetting("Auth:JwtKey", TestAuth.JwtKey);
        builder.UseSetting("Auth:OfficerUsername", TestAuth.OfficerUsername);
        builder.UseSetting("Auth:OfficerPassword", TestAuth.OfficerPassword);
        builder.UseSetting("Auth:AdminUsername", TestAuth.AdminUsername);
        builder.UseSetting("Auth:AdminPassword", TestAuth.AdminPassword);
        // The suite exercises ticket money in the expected cash; ShiftSummaryTicketsOffTests build the host with it off.
        builder.UseSetting("Features:TicketEntries", _ticketEntries ? "true" : "false");
        builder.ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IClock>(Clock));
            // Test-only probe routes (e.g. /test/admin-only) live in the test assembly.
            services.AddControllers().AddApplicationPart(typeof(ApiFactory).Assembly);
        });
    }
}

public static class TestAuth
{
    public const string JwtKey = "test-jwt-key-test-jwt-key-test-jwt-key-0123456789";
    public const string OfficerUsername = "counter";
    public const string OfficerPassword = "officer-test-pw";
    public const string AdminUsername = "rmc-admin";
    public const string AdminPassword = "admin-test-pw";
}

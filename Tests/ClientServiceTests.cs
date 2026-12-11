using System;
using System.Text.Json;
using System.Threading.Tasks;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Repositories.Implementations.Clients;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Auth.Web.Tests;

public class ClientServiceTests
{
    [Fact]
    public async Task GetAsync_Observes_Suspension_Even_When_Client_Is_Already_Tracked()
    {
        var name = Guid.NewGuid().ToString();
        await using var request = CreateDb(name);
        var tracked = new ApplicationClient { ClientId = "A" };
        request.Add(tracked);
        await request.SaveChangesAsync();
        await using (var writer = CreateDb(name))
        {
            var persisted = await writer.ApplicationClients.SingleAsync();
            persisted.IsActive = false;
            await writer.SaveChangesAsync();
        }

        var repository = new ClientRepository(request);
        Assert.True(tracked.IsActive);
        Assert.False((await repository.GetAsync("A"))!.IsActive);
        Assert.False(Assert.Single(await repository.GetAllAsync()).IsActive);
    }

    [Fact]
    public void Local_Allowance_Is_Not_An_Ownership_Match()
    {
        using var db = CreateDb(Guid.NewGuid().ToString());
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DevelopmentRedirects:A"] = "https://localhost:7444/a/"
        }).Build();
        var service = new Auth.Web.Services.Implementations.Clients.ClientService(
            new ClientRepository(db), configuration: configuration,
            httpContextAccessor: new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = context });
        var a = new ApplicationClient { ClientId = "A" };
        var b = new ApplicationClient { ClientId = "B" };
        var url = "https://localhost:7444/a/page";

        Assert.True(service.IsReturnUrlAllowed(b, url));
        Assert.True(service.MatchesReturnUrl(a, url));
        Assert.False(service.MatchesReturnUrl(b, url));
    }

    [Fact]
    public void DevelopmentRedirect_RemovesDeployedApplicationPrefix()
    {
        using var db = CreateDb(Guid.NewGuid().ToString());
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Host = new Microsoft.AspNetCore.Http.HostString("localhost");
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["DevelopmentRedirects:LOYS TEST"] = "https://localhost:7033/"
            }).Build();
        var service = new Auth.Web.Services.Implementations.Clients.ClientService(
            new ClientRepository(db), configuration: configuration,
            httpContextAccessor: new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = context });
        var client = new ApplicationClient
        {
            ClientId = "LOYS TEST", Description = "LOYS",
            AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://server/loys/" })
        };
        Assert.Equal("https://localhost:7033/home?x=1", service.ResolveReturnUrlForCurrentEnvironment(client, "https://server/loys/home?x=1"));
    }

    [Theory]
    [InlineData("https://server/loys/home", true)]
    [InlineData("https://server/loys", true)]
    [InlineData("https://server/loys/", true)]
    [InlineData("https://server/sai/home", false)]
    [InlineData("https://server/loys-other/home", false)]
    [InlineData("https://server/loys/../sai/home", false)]
    [InlineData("https://other/loys/home", false)]
    public void ReturnUrl_IsRestrictedToApplicationPath(string url, bool expected)
    {
        using var db = CreateDb(Guid.NewGuid().ToString());
        var service = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient
        {
            ClientId = "LOYS TEST", Description = "LOYS",
            AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://server/loys/" })
        };
        Assert.Equal(expected, service.IsReturnUrlAllowed(client, url));
    }

    [Theory]
    [InlineData("https://server/loys/")]
    [InlineData("https://server/loys")]
    public void LandingUrl_PreservesApplicationPath(string baseUrl)
    {
        using var db = CreateDb(Guid.NewGuid().ToString());
        var service = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient
        {
            ClientId = "LOYS TEST", Description = "LOYS",
            AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { baseUrl }),
            DefaultLandingPage = "/home"
        };
        Assert.Equal("https://server/loys/home", service.GetLandingUrl(client));
    }

    private static AuthDbContext CreateDb(string dbName)
    {
        var opts = new DbContextOptionsBuilder<AuthDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new AuthDbContext(opts);
    }

    [Fact]
    public async Task GetAsync_Returns_Client_WhenExists()
    {
        var dbName = Guid.NewGuid().ToString();
        using var db = CreateDb(dbName);
        var client = new ApplicationClient { ClientId = "cli1", Description = "Cliente 1", AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://x/a" }) };
        db.ApplicationClients.Add(client);
        await db.SaveChangesAsync();

        var svc = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var fetched = await svc.GetAsync("cli1");

        Assert.NotNull(fetched);
        Assert.Equal("Cliente 1", fetched!.Description);
    }

    [Fact]
    public void IsReturnUrlAllowed_Returns_True_For_Matching_Url()
    {
        var db = CreateDb(Guid.NewGuid().ToString());
        var svc = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient { ClientId = "c1", Description = "Cliente 1", AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://app/x" }) };

        var ok = svc.IsReturnUrlAllowed(client, "https://app/x");
        Assert.True(ok);
    }

    [Fact]
    public void IsReturnUrlAllowed_Returns_False_For_NonMatching_Url()
    {
        var db = CreateDb(Guid.NewGuid().ToString());
        var svc = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient { ClientId = "c2", Description = "Cliente 2", AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://app/x" }) };

        var ok = svc.IsReturnUrlAllowed(client, "https://other/x");
        Assert.False(ok);
    }

    [Fact]
    public void IsReturnUrlAllowed_Returns_False_For_MalformedJson()
    {
        var db = CreateDb(Guid.NewGuid().ToString());
        var svc = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient { ClientId = "c3", Description = "Cliente 3", AllowedReturnUrlsJson = "NOT JSON" };

        var ok = svc.IsReturnUrlAllowed(client, "https://any");
        Assert.False(ok);
    }

    [Fact]
    public void GetLandingUrl_Uses_Client_Default_Or_Base()
    {
        var db = CreateDb(Guid.NewGuid().ToString());
        var svc = new Auth.Web.Services.Implementations.Clients.ClientService(new ClientRepository(db));
        var client = new ApplicationClient
        {
            ClientId = "c4",
            Description = "Cliente",
            AllowedReturnUrlsJson = JsonSerializer.Serialize(new[] { "https://app/Startup.aspx" }),
            DefaultLandingPage = "/admin-home"
        };

        Assert.Equal("https://app/admin-home", svc.GetLandingUrl(client));
        Assert.Equal("https://app/Startup.aspx", svc.GetLandingUrl(client, useClientDefaultLandingPage: false));
    }
}

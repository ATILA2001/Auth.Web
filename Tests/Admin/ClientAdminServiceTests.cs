using Auth.Web.Services.Implementations.Admin;
using Auth.Web.Data;
using Auth.Web.Data.Entities;
using Auth.Web.Application.Admin.Dtos;
using Auth.Web.Components.Admin.Clients;
using Auth.Web.Services.Abstractions.Admin;
using Auth.Web.Services.Abstractions.Clients;
using Auth.Web.Repositories.Abstractions.Admin;
using Auth.Web.Repositories.Implementations.Admin;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore.Storage;

namespace Auth.Web.Tests.Admin;

public class ClientAdminServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Toggle_Write_Error_Uses_Persisted_State_Or_Last_Known_Value(bool canRead)
    {
        var admin = new Mock<IAdminClientService>();
        var row = new ApplicationClientAdminDto { Id = 1, ClientId = "A", IsActive = true };
        admin.Setup(service => service.SetActiveAsync(row.Id, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Write failed"));
        var read = admin.Setup(service => service.GetClientAsync(row.Id, It.IsAny<CancellationToken>()));
        if (canRead)
        {
            // Another administrator suspended A since the grid loaded.
            read.ReturnsAsync(new ApplicationClientAdminDto { Id = row.Id, IsActive = false });
        }
        else
        {
            read.ThrowsAsync(new InvalidOperationException("Read failed"));
        }

        var result = await new ClientsViewModel(admin.Object).SetActiveAsync(row, false);

        Assert.Equal(ClientsVmOutcome.Error, result.Outcome);
        Assert.Equal("Write failed", result.Message);
        Assert.Equal(!canRead, row.IsActive);
    }

    [Fact]
    public async Task SetActiveAsync_Persists_Desired_State_Without_Changing_Client_Fields()
    {
        var services = new ServiceCollection();
        var dbName = Guid.NewGuid().ToString();
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName));
        services.AddScoped<IClientService>(_ => Mock.Of<IClientService>());
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAdminClientService, ClientAdminService>();
        await using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var admin = scope.ServiceProvider.GetRequiredService<IAdminClientService>();
        var id = await admin.CreateClientAsync("A", "App A", null, ["https://a.example.test"], null);

        Assert.True((await admin.GetClientAsync(id))!.IsActive);
        await admin.SetActiveAsync(id, false);
        await admin.SetActiveAsync(id, false);
        await admin.UpdateClientAsync(id, "A", "Edited", null, ["https://a.example.test"], null);
        var suspended = (await admin.GetClientAsync(id))!;
        Assert.False(suspended.IsActive);
        Assert.Equal("Edited", suspended.Description);

        await admin.SetActiveAsync(id, true);
        Assert.True((await admin.GetClientAsync(id))!.IsActive);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => admin.SetActiveAsync(id + 1, false));
    }

    [Fact]
    public async Task CreateClientAsync_Rejects_Empty_Description()
    {
        var clientSvcMock = new Mock<IClientService>();
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => clientSvcMock.Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAdminClientService, ClientAdminService>();
        var provider = services.BuildServiceProvider();

        var admin = provider.GetRequiredService<IAdminClientService>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.CreateClientAsync("cli1", " ", null, ["https://app/a"], null));

        Assert.Equal("La descripción no puede estar vacía.", exception.Message);
    }

    [Fact]
    public async Task CreateClientAsync_Rejects_Invalid_Icon()
    {
        var clientSvcMock = new Mock<IClientService>();
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => clientSvcMock.Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAdminClientService, ClientAdminService>();
        var provider = services.BuildServiceProvider();

        var admin = provider.GetRequiredService<IAdminClientService>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => admin.CreateClientAsync("cli1", "Cliente 1", "Dashboard", ["https://app/a"], null));

        Assert.Equal("El ícono debe usar letras minúsculas, números o guiones bajos.", exception.Message);
    }

    [Fact]
    public async Task CreateClientAsync_Persists_Client_With_Urls()
    {
        var clientSvcMock = new Mock<IClientService>();
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => clientSvcMock.Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAdminClientService, ClientAdminService>();
        var provider = services.BuildServiceProvider();

        var admin = provider.GetRequiredService<IAdminClientService>();
        var id = await admin.CreateClientAsync("cli1", "Cliente 1", "dashboard", new[] { "https://app/a", "https://app/b" }, "/inicio");

        Assert.True(id > 0);
        var list = await admin.GetClientsAsync();
        Assert.Single(list);
        var dto = list.Single();
        Assert.Equal("cli1", dto.ClientId);
        Assert.Equal("Cliente 1", dto.Description);
        Assert.Equal("dashboard", dto.Icon);
        Assert.Contains("https://app/a", dto.AllowedReturnUrls);
        Assert.Equal("/inicio", dto.DefaultLandingPage);
    }

    [Fact]
    public async Task GetClientsAsync_Deserializes_Allowed_Return_Urls()
    {
        var dbName = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot();
        var services = new ServiceCollection();
        services.AddDbContext<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddDbContextFactory<AuthDbContext>(opts => opts.UseInMemoryDatabase(dbName, root));
        services.AddScoped<IClientService>(_ => new Mock<IClientService>().Object);
        services.AddScoped<IClientAdminRepository, ClientAdminRepository>();
        services.AddScoped<IAdminClientService, ClientAdminService>();
        var provider = services.BuildServiceProvider();

        using (var seedScope = provider.CreateScope())
        {
            var dbSeed = seedScope.ServiceProvider.GetRequiredService<AuthDbContext>();
            dbSeed.ApplicationClients.Add(new ApplicationClient
            {
                ClientId = "cli2",
                Description = "Cliente 2",
                AllowedReturnUrlsJson = System.Text.Json.JsonSerializer.Serialize(new[] { "https://x/y", "https://x/z" })
            });
            await dbSeed.SaveChangesAsync();
        }
        var admin = provider.GetRequiredService<IAdminClientService>();
        var list = await admin.GetClientsAsync();
        Assert.NotEmpty(list);
        var dto = list.Single(c => c.ClientId == "cli2");
        Assert.Contains("https://x/y", dto.AllowedReturnUrls);
        Assert.Contains("https://x/z", dto.AllowedReturnUrls);
    }
}

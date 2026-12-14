using Microsoft.EntityFrameworkCore;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Tests.Helpers;

public sealed class InMemoryDbContextFactory : IDbContextFactory<AppDbContext>
{
    private readonly DbContextOptions<AppDbContext> _options;

    public InMemoryDbContextFactory(string? dbName = null)
    {
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName ?? $"SmartCampusTest_{Guid.NewGuid():N}")
            .Options;
    }

    public AppDbContext CreateDbContext() => new(_options);

    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new AppDbContext(_options));
}

public sealed class PassthroughSecretProtector : SmartCampus.Core.Interfaces.ISecretProtector
{
    public string Protect(string plainText) => plainText;
    public string? Unprotect(string? protectedText) => protectedText;
}


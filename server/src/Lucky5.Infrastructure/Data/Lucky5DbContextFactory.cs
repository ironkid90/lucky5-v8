namespace Lucky5.Infrastructure.Data;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

public sealed class Lucky5DbContextFactory : IDesignTimeDbContextFactory<Lucky5DbContext>
{
    public Lucky5DbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("LUCKY5_DATABASE_CONNECTION")
            ?? throw new InvalidOperationException("Set LUCKY5_DATABASE_CONNECTION to the database for this EF command.");
        return new Lucky5DbContext(new DbContextOptionsBuilder<Lucky5DbContext>().UseNpgsql(connection).Options);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Parabellum.Infrastructure.Persistence;

public sealed class ParabellumDesignTimeDbContextFactory : IDesignTimeDbContextFactory<ParabellumDbContext>
{
    public ParabellumDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__DirectDatabase")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__Database")
            ?? "Host=localhost;Port=5432;Database=parabellum;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<ParabellumDbContext>();
        optionsBuilder.UseNpgsql(connectionString, npgsql =>
        {
            npgsql.MigrationsHistoryTable("__ef_migrations_history", "public");
        });

        return new ParabellumDbContext(optionsBuilder.Options);
    }
}

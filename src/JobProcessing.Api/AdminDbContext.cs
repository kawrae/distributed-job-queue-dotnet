using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

public sealed class AdminDbContext(DbContextOptions<AdminDbContext> options)
    : IdentityDbContext<IdentityUser>(options);

// Tooling never starts the API or connects to a database to generate migrations.
public sealed class AdminDbContextFactory : IDesignTimeDbContextFactory<AdminDbContext>
{
    public AdminDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<AdminDbContext>()
        .UseNpgsql("Host=localhost;Database=jobs", options => options.MigrationsHistoryTable("__AdminMigrationsHistory"))
        .Options);
}

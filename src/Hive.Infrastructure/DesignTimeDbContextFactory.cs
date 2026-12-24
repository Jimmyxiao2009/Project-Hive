using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Hive.Infrastructure;

public sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<HiveDbContext>
{
    public HiveDbContext CreateDbContext(string[] args)
    {
        var path = Environment.GetEnvironmentVariable("HIVE_DB_PATH") ?? "data/hive.db";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var options = new DbContextOptionsBuilder<HiveDbContext>().UseSqlite($"Data Source={path}").Options;
        return new HiveDbContext(options);
    }
}

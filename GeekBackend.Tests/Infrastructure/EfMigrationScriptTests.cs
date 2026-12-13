using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GeekBackend.Tests.Infrastructure;

/// <summary>
/// A fresh database (a new environment, the integration tests) is built from every EF migration GeekRepository applies at startup.
/// Scripting them needs no database, and fails the same way building one would: for example a data step on a table whose entity
/// later left the model.
/// </summary>
public class EfMigrationScriptTests
{
    private const string Conn = "Host=localhost;Database=unused;Username=unused;Password=unused";

    private static DbContextOptions<T> Options<T>() where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseNpgsql(Conn).ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options;

    public static TheoryData<string> Contexts() =>
        ["Platform", "ContentWriter", "ContentWriterV3", "ContentWriterV4", "ContentWriterV2", "ContentCreator", "ContentCreatorV2"];

    [Theory]
    [MemberData(nameof(Contexts))]
    public void Every_migration_scripts_on_an_empty_database(string name)
    {
        using DbContext db = name switch
        {
            "Platform" => new AppDbContext(Options<AppDbContext>()),
            "ContentWriter" => new ContentWriterDbContext(Options<ContentWriterDbContext>()),
            "ContentWriterV3" => new ContentWriterV3DbContext(Options<ContentWriterV3DbContext>()),
            "ContentWriterV4" => new ContentWriterV4DbContext(Options<ContentWriterV4DbContext>()),
            "ContentWriterV2" => new ContentWriterV2DbContext(Options<ContentWriterV2DbContext>()),
            "ContentCreator" => new ContentCreatorDbContext(Options<ContentCreatorDbContext>()),
            _ => new ContentCreatorV2DbContext(Options<ContentCreatorV2DbContext>()),
        };
        var script = db.GetService<IMigrator>().GenerateScript();
        Assert.False(string.IsNullOrWhiteSpace(script));
    }
}

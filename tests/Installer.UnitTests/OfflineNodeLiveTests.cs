using FluentAssertions;
using Installer.Actions.Database;
using Installer.Core.Packs;
using Installer.Core.Schema;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;
using SharedKernel.Configuration;
using SharedKernel.Contracts;
using SharedKernel.Packs;
using SharedKernel.Security;

namespace Installer.UnitTests;

/// <summary>
/// The whole node side on a real server and the REAL baseline: a site data pack cut by
/// <c>l2r2 db carve-out</c> with its id blocks is loaded, every counter is in its block, the ERP's
/// account can write what it must and not the read-only masters, and a ledger pack with its
/// evidence goes out. Needs EPACS_TEST_MYSQL (a root connection), EPACS_TEST_MYSQL_BIN,
/// EPACS_TEST_META (a checkout of l2r2-platform-build at r2-stable-offline) and
/// EPACS_TEST_SITEDATA (the unsigned .epdata directory). With EPACS_TEST_PACK_OUT the ledger pack
/// is left there for db/offline/bench_ingest.py. Uses and drops the database epacs_offline_live.
/// </summary>
[Collection(LiveMySql.Name)]
public sealed class OfflineNodeLiveTests : IDisposable
{
    private const string Db = "epacs_offline_live";
    private const string User = "epacs_offline_live";
    private static readonly string? Conn = Environment.GetEnvironmentVariable("EPACS_TEST_MYSQL");
    private static readonly string? Bin = Environment.GetEnvironmentVariable("EPACS_TEST_MYSQL_BIN");
    private static readonly string? Meta = Environment.GetEnvironmentVariable("EPACS_TEST_META");
    private static readonly string? SiteData = Environment.GetEnvironmentVariable("EPACS_TEST_SITEDATA");
    private static bool Available => new[] { Conn, Bin, Meta, SiteData }.All(v => !string.IsNullOrWhiteSpace(v));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "epacs-offline-live", Guid.NewGuid().ToString("N"));

    [SkippableFact]
    public async Task A_society_is_loaded_into_its_blocks_posts_there_and_sends_its_books_back()
    {
        Skip.IfNot(Available, "EPACS_TEST_MYSQL, EPACS_TEST_MYSQL_BIN, EPACS_TEST_META and EPACS_TEST_SITEDATA are not all set");

        // ── Arrange: the node as the installer leaves it before --site-data ─
        var b = new MySqlConnectionStringBuilder(Conn!) { Database = "" };
        await RunAsync(b.ConnectionString,
            $"DROP DATABASE IF EXISTS {Db}; CREATE DATABASE {Db}; DROP USER IF EXISTS '{User}'@'localhost'; CREATE USER '{User}'@'localhost'; " +
            $"GRANT SELECT, INSERT, UPDATE, DELETE, EXECUTE, SHOW VIEW ON `{Db}`.* TO '{User}'@'localhost'");
        var installer = Options.Create(new InstallerOptions { DataRoot = Path.Combine(_root, "data"), BinaryRoot = Path.Combine(_root, "opt") });
        var config = Directory.CreateDirectory(Path.Combine(_root, "data", "config")).FullName;
        var recorded = Directory.CreateDirectory(Path.Combine(_root, "data", "installer")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(_root, "opt", "current", "mysql", "bin")).FullName;
        File.CreateSymbolicLink(Path.Combine(bin, "mysql"), Path.Combine(Bin!, "mysql"));
        File.CreateSymbolicLink(Path.Combine(bin, "mysqldump"), Path.Combine(Bin!, "mysqldump"));
        foreach (var file in (string[])["db/pacs-table-classification.json", "db/offline/society_controls.sql", "db/accounting_invariants.sql", "db/offline/node-readonly-masters.json"])
        {
            File.Copy(Path.Combine(Meta!, file), Path.Combine(config, Path.GetFileName(file)));
        }

        var services = Options.Create(new ServicesOptions { MySql = new MySqlServiceOptions { Port = (int)b.Port, DatabaseName = Db, ApplicationUser = User } });
        var secrets = new SecretStore(installer, NullLogger<SecretStore>.Instance);
        await secrets.StoreAsync("mysql.root.password", b.Password);
        var mysql = new MySqlAccess(installer, services, secrets, new ProcessRunner());
        var baseline = Path.Combine(Meta!, "db", "stable_baseline_ddl.sql");
        await mysql.ApplySqlAsync(baseline, CancellationToken.None);
        File.WriteAllText(Path.Combine(recorded, "baseline.sha256"),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(baseline))).ToLowerInvariant());

        var manifest = System.Text.Json.JsonSerializer.Deserialize<PackManifest>(await File.ReadAllBytesAsync(Path.Combine(SiteData!, PackEnvelope.ManifestFile)))!;
        var site = new SiteConfigPack { Signature = "s", PacsId = manifest.PacsId, StateCode = manifest.State, DataRoot = installer.Value.DataRoot };
        var packs = Options.Create(new PacksOptions { RequireSignedInbound = false });
        var offline = Options.Create(new OfflineNodeOptions { IdBlocks = true, PackEvidence = true, MastersReadOnly = true });
        var fingerprinter = new MySqlSchemaFingerprinter(NullLogger<MySqlSchemaFingerprinter>.Instance);
        var blocks = new IdBlockEngine(mysql, offline, packs, installer, services, NullLogger<IdBlockEngine>.Instance);
        var applier = new PolicyPackApplier(mysql, fingerprinter, new CmsCodeSigner(() => null), packs, installer, services, NullLogger<PolicyPackApplier>.Instance, blocks);

        // ── The society arrives; every counter is in its block ─────────────
        await applier.ApplyAsync(SiteData!, PackType.SiteData, site);
        var usage = await blocks.EnsureAsync(site);
        usage.Should().HaveCount(manifest.IdBlocks!.Count).And.OnlyContain(u => u.NextId == u.Lo);

        // ── Masters read-only, everything else as before ───────────────────
        var grants = new MasterTableGrants(mysql, offline, installer, services, NullLogger<MasterTableGrants>.Instance);
        (await grants.ApplyAsync()).Should().BeGreaterThan(100);
        (await grants.ApplyAsync()).Should().BeGreaterThan(100, "running it again changes nothing");
        (await PrivilegesAsync(mysql, "cm_occupationmaster")).Should().BeEmpty("a master nothing writes");
        (await PrivilegesAsync(mysql, "fa_vouchermain")).Should().Contain("Insert");

        // ── The node posts: the new row takes the block's first id ─────────
        var first = usage.Single(u => u.Table == "cus_dividendpayments");
        var insert = "SET FOREIGN_KEY_CHECKS=0; INSERT INTO cus_dividendpayments (DividendSlno,AdmissionNoPkey,FinancialYearMaster,Amount,VoucherId,PaidDate,PacsId) " +
                     $"VALUES (1,1,1,250.50,1,NOW(),{site.PacsId})";
        await mysql.ExecuteAsync(insert, CancellationToken.None);
        (await mysql.QueryAsync("SELECT MAX(PaymentId) FROM cus_dividendpayments", CancellationToken.None))[0][0].Should().Be(first.Lo.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // ── The pack: whole, with its evidence, and the near-empty block asks for another ──
        await mysql.ExecuteAsync($"ALTER TABLE cus_dividendpayments AUTO_INCREMENT = {first.Lo + (first.Hi - first.Lo + 1) * 8 / 10 + 1}", CancellationToken.None);
        var exporter = new LedgerPackExporter(mysql, fingerprinter, packs, installer, services, NullLogger<LedgerPackExporter>.Instance,
            blocks, new PackEvidence(mysql, offline, installer, NullLogger<PackEvidence>.Instance));
        var (dir, ledger) = await exporter.ExportAsync(site);
        (ledger.Tables.Count + ledger.EmptyTables!.Count + ledger.AbsentTables!.Count + 2).Should()
            .Be((await TableClassification.LoadAsync(Path.Combine(config, "pacs-table-classification.json"))).Society.Count, "every society table but the two the state rebuilds is accounted for");
        ledger.Attachments.Should().HaveCount(3);
        (await File.ReadAllTextAsync(Path.Combine(dir, PackEnvelope.ChecksDirectory, PackEvidence.ColumnsFile))).Should()
            .Contain("created_at", "a column with a default is still the node's to send").And.Contain("decimal(18,2)");
        ledger.IdBlockRequests.Should().ContainSingle(r => r.Table == "cus_dividendpayments" && r.UsedPercent == 80);

        // ── Out of ids: the next insert is refused, by name ────────────────
        await mysql.ExecuteAsync($"ALTER TABLE cus_dividendpayments AUTO_INCREMENT = {first.Lo + (first.Hi - first.Lo + 1) * 96 / 100}", CancellationToken.None);
        await blocks.EnsureAsync(site);
        var refused = () => mysql.ExecuteAsync(insert, CancellationToken.None);
        (await refused.Should().ThrowAsync<MySqlException>()).Which.Message.Should().Contain("No ids left for cus_dividendpayments");

        if (Environment.GetEnvironmentVariable("EPACS_TEST_PACK_OUT") is { Length: > 0 } output)
        {
            foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(output, Path.GetFileName(dir), Path.GetRelativePath(dir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }
        }
    }

    private static async Task<string> PrivilegesAsync(MySqlAccess mysql, string table) =>
        (await mysql.QueryAsync($"SELECT Table_priv FROM mysql.tables_priv WHERE Db='{Db}' AND User='{User}' AND Table_name='{table}'", CancellationToken.None)) is [var row, ..] ? row[0] ?? "" : "";

    private static async Task RunAsync(string connection, string sql)
    {
        await using var conn = new MySqlConnection(connection);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        if (Available)
        {
            using var conn = new MySqlConnection(new MySqlConnectionStringBuilder(Conn!) { Database = "" }.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DROP DATABASE IF EXISTS {Db}; DROP USER IF EXISTS '{User}'@'localhost'";
            cmd.ExecuteNonQuery();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

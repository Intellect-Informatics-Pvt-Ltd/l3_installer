using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Installer.Core.DependencyInjection;
using Installer.Core.Packs;
using Installer.Core.Pipeline;
using Installer.Core.Schema;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SharedKernel.Configuration;
using SharedKernel.Contracts;
using SharedKernel.Packs;

namespace Installer.UnitTests;

/// <summary>
/// The offline-node switches (D-OFF-1, D-OFF-4, D-OFF-5, G43, G53, G56). Each one is proved twice:
/// off, the node behaves as it did before the switch existed; on, it does what was decided.
/// </summary>
public sealed class OfflineNodeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "epacs-offline-node", Guid.NewGuid().ToString("N"));
    private readonly CounterDatabase _db = new();

    public OfflineNodeTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "pacs-table-classification.json"),
            """{ "society": { "mem_member": "PacsId", "fa_vouchermain": "PacsId", "bdp_factsnapshot": "PacsId", "sb_new": "PacsId" }, "master": ["cm_state"], "excluded": [] }""");
        File.WriteAllText(Path.Combine(_root, "config", PackEvidence.ControlsSql), "-- controls");
        File.WriteAllText(Path.Combine(_root, "config", PackEvidence.InvariantsSql), "-- invariants");
        _db.Counters["mem_member"] = 41;
        _db.Counters["fa_vouchermain"] = 900;
        _db.Counters["cm_state"] = 30;
    }

    private static SiteConfigPack Site => new() { Signature = "s", PacsId = "1041", StateCode = "GJ", DataRoot = "/ignored" };
    private IOptions<InstallerOptions> Installer => Options.Create(new InstallerOptions { DataRoot = _root, BinaryRoot = "/opt/x" });

    private IdBlockEngine Blocks(bool on = true) => new(
        _db, Options.Create(new OfflineNodeOptions { IdBlocks = on }), Options.Create(new PacksOptions()), Installer,
        Options.Create(new ServicesOptions()), NullLogger<IdBlockEngine>.Instance);

    private static IdBlock Block(string table, long lo, long hi) => new() { Table = table, Column = "Id", Lo = lo, Hi = hi };

    private static PackManifest Manifest(PackType type, params IdBlock[] blocks) => new()
    {
        PacsId = "1041", State = "GJ", PackType = type, PackSeq = 1, PrevPackHash = PackManifest.Genesis, SchemaFingerprint = "a",
        ProducedAt = DateTimeOffset.UnixEpoch, ProducerVersion = "t", Tables = [], IdBlocks = blocks.Length == 0 ? null : blocks
    };

    private static readonly IdBlock[] Both = [Block("mem_member", 10_001, 11_000), Block("FA_VoucherMain", 50_001, 51_000)];

    private static Task Impose(IdBlockEngine engine, params IdBlock[] blocks) => engine.ImposeAsync(Site, Manifest(PackType.SiteData, blocks));

    // ── Id blocks ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Off_nothing_is_read_or_moved_and_a_pack_that_brings_blocks_is_refused_not_ignored()
    {
        var engine = Blocks(on: false);

        await Impose(engine);
        (await engine.EnsureAsync(Site)).Should().BeEmpty();
        _db.Statements.Should().BeEmpty();

        var act = () => Impose(engine, Both);
        (await act.Should().ThrowAsync<PackException>()).Which.Refusal.Should().Be(PackRefusal.IdBlocks);
        _db.Statements.Should().BeEmpty();
    }

    [Fact]
    public async Task Every_society_counter_starts_at_its_block_and_a_master_is_left_alone()
    {
        await Impose(Blocks(), Both);

        _db.Counters["mem_member"].Should().Be(10_001);
        _db.Counters["fa_vouchermain"].Should().Be(50_001, "table names match whatever their case");
        _db.Counters["cm_state"].Should().Be(30);
    }

    [Fact]
    public async Task A_table_without_a_block_or_a_pack_without_any_is_refused()
    {
        var partial = () => Impose(Blocks(), Both[0]);
        (await partial.Should().ThrowAsync<PackException>()).Which.Message.Should().Contain("fa_vouchermain");

        var none = () => Impose(Blocks());
        (await none.Should().ThrowAsync<PackException>()).Which.Message.Should().Contain("offline reserve");
    }

    [Fact]
    public async Task A_counter_that_fell_back_after_a_restore_is_raised_again()
    {
        await Impose(Blocks(), Both);
        _db.Counters["mem_member"] = 41;

        await Blocks().EnsureAsync(Site);

        _db.Counters["mem_member"].Should().Be(10_001);
    }

    [Fact]
    public async Task The_state_is_asked_at_80_percent_the_table_stops_at_95_and_the_next_block_starts_it_again()
    {
        var engine = Blocks();
        await Impose(engine, Both);

        _db.Counters["mem_member"] = 10_001 + 800;
        var usage = await engine.EnsureAsync(Site);
        usage.Where(engine.NeedsMore).Should().ContainSingle().Which.Should().Match<IdBlockUsage>(u => u.Table == "mem_member" && u.UsedPercent == 80);
        _db.Triggers.Should().BeEmpty("80% asks, it does not stop anyone");

        _db.Counters["mem_member"] = 10_001 + 950;
        await engine.EnsureAsync(Site);
        await engine.EnsureAsync(Site);
        _db.Triggers.Should().ContainSingle().Which.Value.Should().Be("mem_member");

        await engine.ImposeAsync(Site, Manifest(PackType.Policy, Block("mem_member", 70_001, 71_000)));
        _db.Triggers.Should().BeEmpty();
        _db.Counters["mem_member"].Should().Be(70_001, "the last of the old block is given up: it could run out between two sweeps");
        (await engine.EnsureAsync(Site)).Where(engine.NeedsMore).Should().BeEmpty();
    }

    [Fact]
    public async Task A_block_used_to_its_last_id_is_not_an_overflow_but_one_id_further_is_and_stays_one()
    {
        var engine = Blocks();
        await Impose(engine, Both);

        _db.Counters["mem_member"] = 11_001;
        (await engine.EnsureAsync(Site)).Should().NotContain(u => u.Overflow);

        _db.Counters["mem_member"] = 11_005;
        (await engine.EnsureAsync(Site)).Should().ContainSingle(u => u.Overflow);
        await engine.ImposeAsync(Site, Manifest(PackType.Policy, Block("mem_member", 70_001, 71_000)));
        (await engine.EnsureAsync(Site)).Should().ContainSingle(u => u.Overflow, "a new block does not repair rows that already hold the state's ids");

        var act = () => Exporter(new OfflineNodeOptions { IdBlocks = true }).ExportAsync(Site);
        (await act.Should().ThrowAsync<PackException>()).Which.Refusal.Should().Be(PackRefusal.IdBlocks);
    }

    [Fact]
    public async Task Overlapping_or_backward_blocks_are_refused_before_anything_is_stored()
    {
        foreach (var bad in new[] { Block("mem_member", 10_500, 12_000), Block("mem_member", 20, 10) })
        {
            var act = () => Impose(Blocks(), [.. Both, bad]);
            await act.Should().ThrowAsync<PackException>();
        }

        File.Exists(Path.Combine(_root, "sync", "id-blocks.json")).Should().BeFalse();
    }

    // ── Pack evidence ────────────────────────────────────────────────────────

    private LedgerPackExporter Exporter(OfflineNodeOptions options)
    {
        var offline = Options.Create(options);
        var fingerprinter = new Mock<ISchemaFingerprinter>();
        string[] tables = ["mem_member", "fa_vouchermain", "bdp_factsnapshot"];
        fingerprinter.Setup(f => f.CaptureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new SchemaFingerprint
        {
            DatabaseName = "epacs", StackVersion = "1", CapturedAt = DateTimeOffset.UnixEpoch, Views = [], FingerprintHash = "a",
            Tables = tables.ToDictionary(t => t, t => new TableFingerprint
            {
                Name = t, Engine = "InnoDB", Collation = "c", Columns = new Dictionary<string, ColumnFingerprint>(),
                Indexes = new Dictionary<string, IReadOnlyList<string>>(), PrimaryKey = [], ForeignKeys = []
            })
        });
        return new LedgerPackExporter(
            _db, fingerprinter.Object, Options.Create(new PacksOptions()), Installer, Options.Create(new ServicesOptions()), NullLogger<LedgerPackExporter>.Instance,
            new IdBlockEngine(_db, offline, Options.Create(new PacksOptions()), Installer, Options.Create(new ServicesOptions()), NullLogger<IdBlockEngine>.Instance),
            new PackEvidence(_db, offline, Installer, NullLogger<PackEvidence>.Instance));
    }

    [Fact]
    public async Task Off_the_manifest_has_none_of_the_new_fields_and_no_checks_folder()
    {
        _db.Rows["mem_member"] = 3;
        _db.Rows["bdp_factsnapshot"] = 5;

        var (dir, manifest) = await Exporter(new OfflineNodeOptions()).ExportAsync(Site);

        manifest.Tables.Select(t => t.Table).Should().Equal("bdp_factsnapshot", "mem_member");
        var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, PackEnvelope.ManifestFile))).RootElement;
        json.EnumerateObject().Select(p => p.Name).Should().NotContain(
            ["Episode", "IdBlocks", "IdBlockRequests", "EmptyTables", "AbsentTables", "ClassificationSha256", "Attachments"]);
        Directory.Exists(Path.Combine(dir, PackEnvelope.ChecksDirectory)).Should().BeFalse();
        _db.Scripts.Should().Be(0);
    }

    [Fact]
    public async Task On_every_society_table_is_accounted_for_and_the_books_travel_under_the_manifest()
    {
        _db.Rows["mem_member"] = 3;
        _db.Rows["bdp_factsnapshot"] = 5;

        var (dir, manifest) = await Exporter(new OfflineNodeOptions { PackEvidence = true }).ExportAsync(Site);

        manifest.Tables.Select(t => t.Table).Should().Equal("mem_member");
        manifest.EmptyTables.Should().Equal("fa_vouchermain");
        manifest.AbsentTables.Should().Equal("sb_new");
        manifest.ClassificationSha256.Should().HaveLength(64);
        manifest.Attachments!.Select(a => a.Name).Should().Equal(PackEvidence.ControlsFile, PackEvidence.InvariantsFile, PackEvidence.ColumnsFile);
        var invariants = JsonSerializer.Deserialize<SocietyInvariants>(File.ReadAllBytes(Path.Combine(dir, "checks", PackEvidence.InvariantsFile)))!;
        invariants.Findings.Should().Equal(new Dictionary<string, long> { ["1-UNBALANCED-VOUCHERS"] = 2 });

        File.AppendAllText(Path.Combine(dir, "checks", PackEvidence.ControlsFile), " ");
        var act = () => PackEnvelope.ReadAndVerifyAsync(dir, Mock.Of<SharedKernel.Security.ICodeSigner>(), null, false, "1041", 1, PackManifest.Genesis, null);
        (await act.Should().ThrowAsync<PackException>()).Which.Refusal.Should().Be(PackRefusal.Hash, "altered control totals are altered books");
    }

    [Fact]
    public async Task A_posting_during_the_cut_cuts_it_again_and_one_that_never_stops_writes_no_pack()
    {
        _db.Rows["mem_member"] = 3;
        _db.AfterDump = () => { _db.Rows["mem_member"] = 4; _db.AfterDump = null; };
        var (_, manifest) = await Exporter(new OfflineNodeOptions { PackEvidence = true }).ExportAsync(Site);
        manifest.Tables.Single().Rows.Should().Be(4);

        _db.AfterDump = () => _db.Books++;
        var act = () => Exporter(new OfflineNodeOptions { PackEvidence = true }).ExportAsync(Site);
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("control totals C1");
        Directory.GetDirectories(Path.Combine(_root, "packs", "outbound")).Should().ContainSingle("the first pack; the second was never written");
    }

    [Fact]
    public async Task A_check_that_stopped_half_way_is_not_taken_for_a_clean_one()
    {
        _db.Rows["mem_member"] = 3;
        _db.InvariantsComplete = false;
        var act = () => Exporter(new OfflineNodeOptions { PackEvidence = true }).ExportAsync(Site);
        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData("2026-12-15", "2025-04-01")]
    [InlineData("2027-03-31", "2025-04-01")]
    [InlineData("2027-04-01", "2026-04-01")]
    public void The_control_totals_cover_the_open_year_and_the_one_before(string today, string from) =>
        PackEvidence.ControlsFrom(DateOnly.Parse(today, CultureInfo.InvariantCulture)).Should().Be(DateOnly.Parse(from, CultureInfo.InvariantCulture));

    // ── What the sync agent is told ──────────────────────────────────────────

    private SharedKernel.Security.SecretStore Secrets() => new(Options.Create(new InstallerOptions { DataRoot = _root }), NullLogger<SharedKernel.Security.SecretStore>.Instance);

    private OfflineNodeSetup Setup(OfflineNodeOptions offline, string? pfx = null, string env = "EPACS_TEST_NO_SUCH_VARIABLE") => new(
        Options.Create(new InstallerOptions { DataRoot = _root, BinaryRoot = "/opt/epacs", ExpectedSigningThumbprint = "AB12" }),
        Options.Create(new ServicesOptions { MySql = new MySqlServiceOptions { Port = 3399, DatabaseName = "node_db" } }),
        Options.Create(new PacksOptions { SigningPfxPath = pfx, SigningPfxPasswordEnv = env, ExportIntervalMinutes = 60 }),
        Options.Create(offline), Mock.Of<IMasterTableGrants>(), Secrets());

    private async Task<VerifiedMedia> MediaAsync()
    {
        var media = Path.Combine(_root, "media");
        return await VerifiedMedia.OpenAsync(MediumFixture.Write(media), media, Path.Combine(_root, "staging"));
    }

    [Fact]
    public async Task The_agent_resolves_the_settings_the_node_was_installed_with_and_the_environment_still_wins()
    {
        await Setup(new OfflineNodeOptions { IdBlocks = true }).PrepareAsync(await MediaAsync());

        var configuration = new ConfigurationBuilder()
            .AddJsonFile(OfflineNodeSetup.PathFor(_root))
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Packs:ApplyIntervalMinutes"] = "5" })
            .Build();
        var services = new ServiceCollection().AddSingleton<IConfiguration>(configuration).AddLogging();
        services.AddInstaller(configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IOptions<InstallerOptions>>().Value.Should().Match<InstallerOptions>(o => o.DataRoot == _root && o.BinaryRoot == "/opt/epacs" && o.ExpectedSigningThumbprint == "AB12");
        provider.GetRequiredService<IOptions<ServicesOptions>>().Value.MySql.Should().Match<MySqlServiceOptions>(m => m.Port == 3399 && m.DatabaseName == "node_db");
        provider.GetRequiredService<IOptions<PacksOptions>>().Value.Should().Match<PacksOptions>(p => p.ExportIntervalMinutes == 60 && p.ApplyIntervalMinutes == 5 && p.SigningPfxPath == null && p.Root == "${DataRoot}/packs");
        provider.GetRequiredService<IOptions<OfflineNodeOptions>>().Value.Should().Match<OfflineNodeOptions>(o => o.IdBlocks && !o.PackEvidence && !o.MastersReadOnly);
    }

    [Fact]
    public async Task The_site_key_and_its_password_stay_on_the_node_so_the_agent_can_sign_after_a_restart()
    {
        var env = $"EPACS_TEST_PFX_{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");
        var delivered = Path.Combine(_root, "usb", "site.pfx");
        Directory.CreateDirectory(Path.GetDirectoryName(delivered)!);
        string thumbprint;
        using (var rsa = System.Security.Cryptography.RSA.Create(2048))
        {
            var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=site", rsa, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
            using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            thumbprint = cert.Thumbprint;
            await File.WriteAllBytesAsync(delivered, cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, password));
        }

        var media = await MediaAsync();
        var refused = () => Setup(new OfflineNodeOptions(), delivered, env).PrepareAsync(media);
        (await refused.Should().ThrowAsync<System.Security.Cryptography.CryptographicException>()).Which.Message.Should().Contain("no password was given").And.Contain(env);

        Environment.SetEnvironmentVariable(env, password);
        try
        {
            (await Setup(new OfflineNodeOptions(), delivered, env).PrepareAsync(media)).Should().Contain(s => s.Contains(thumbprint));
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }

        // As the agent after a reboot: no variable, the delivery medium gone, only what node.json and the store say.
        Directory.Delete(Path.GetDirectoryName(delivered)!, recursive: true);
        (await File.ReadAllTextAsync(OfflineNodeSetup.PathFor(_root))).Should().NotContain(password);
        var packs = new ConfigurationBuilder().AddJsonFile(OfflineNodeSetup.PathFor(_root)).Build().GetSection(PacksOptions.SectionName).Get<PacksOptions>()!;
        using var opened = await SiteKey.OpenAsync(packs.SigningPfxPath!, packs, Secrets(), CancellationToken.None);
        opened.Thumbprint.Should().Be(thumbprint);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(packs.SigningPfxPath!).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task A_switch_whose_file_is_not_on_the_medium_stops_the_install_by_name()
    {
        var media = await MediaAsync();
        foreach (var (options, file) in new[]
                 {
                     (new OfflineNodeOptions { PackEvidence = true }, PackEvidence.ControlsSql),
                     (new OfflineNodeOptions { MastersReadOnly = true }, MasterTableGrants.ListFile)
                 })
        {
            var act = () => Setup(options).PrepareAsync(media);
            (await act.Should().ThrowAsync<VerifiedMediaException>()).Which.Message.Should().Contain(file);
        }
    }

    [Fact]
    public async Task An_agent_that_stops_itself_returns_its_own_exit_code_because_the_health_endpoint_may_be_disposed_twice()
    {
        var endpoint = new SharedKernel.Hosting.HealthEndpoint(0, NullLogger.Instance);
        await endpoint.DisposeAsync();
        var again = async () => await endpoint.DisposeAsync();
        await again.Should().NotThrowAsync();
    }

    [Fact]
    public void Every_switch_is_off_by_default()
    {
        var o = new OfflineNodeOptions();
        typeof(OfflineNodeOptions).GetProperties().Where(p => p.PropertyType == typeof(bool)).Select(p => (bool)p.GetValue(o)!).Should().HaveCount(3).And.OnlyContain(v => !v);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Counters, row counts and stop triggers: what the engines ask MySQL about. The real server is OfflineNodeLiveTests.</summary>
    private sealed class CounterDatabase : IMySqlAccess
    {
        public Dictionary<string, long> Counters { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> Rows { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> Triggers { get; } = new(StringComparer.Ordinal);
        public List<string> Statements { get; } = [];
        public int Scripts { get; private set; }
        public int Books { get; set; }
        public bool InvariantsComplete { get; set; } = true;
        public Action? AfterDump { get; set; }

        public string DatabaseName => "epacs";
        public Task<string> ConnectionStringAsync(CancellationToken ct) => Task.FromResult("Server=fake");
        public Task<string> WatermarkAsync(CancellationToken ct) => Task.FromResult("none");
        public Task<long> CountAsync(string table, string? column, string? value, CancellationToken ct) => Task.FromResult(Rows.GetValueOrDefault(table));
        public Task ApplySqlAsync(string sqlFile, CancellationToken ct) => Task.CompletedTask;

        public Task DumpRowsAsync(string table, string? column, string? value, string outputFile, CancellationToken ct)
        {
            File.WriteAllText(outputFile, $"REPLACE INTO {table}");
            AfterDump?.Invoke();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string?[]>> QueryAsync(string sql, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string?[]>>(sql.Contains("TRIGGER_NAME", StringComparison.Ordinal)
                ? [.. Triggers.Keys.Select(k => new string?[] { k })]
                : sql.Contains("COLUMN_TYPE", StringComparison.Ordinal)
                ? [.. Rows.Keys.Select(t => new string?[] { t, "Id", "bigint" })]
                : [.. Counters.Select(c => new[] { c.Key, c.Value.ToString(CultureInfo.InvariantCulture) })]);

        public Task ExecuteAsync(string sql, CancellationToken ct)
        {
            Statements.Add(sql);
            if (Regex.Match(sql, @"ALTER TABLE `(\w+)` AUTO_INCREMENT = (\d+)") is { Success: true } alter)
            {
                Counters[alter.Groups[1].Value] = long.Parse(alter.Groups[2].Value, CultureInfo.InvariantCulture);
            }
            else if (Regex.Match(sql, @"CREATE TRIGGER `(\w+)` BEFORE INSERT ON `(\w+)`") is { Success: true } create)
            {
                Triggers.Add(create.Groups[1].Value, create.Groups[2].Value);
            }
            else if (Regex.Match(sql, @"DROP TRIGGER IF EXISTS `(\w+)`") is { Success: true } drop)
            {
                Triggers.Remove(drop.Groups[1].Value);
            }

            return Task.CompletedTask;
        }

        public Task<string> RunScriptAsync(string sqlFile, string preamble, CancellationToken ct)
        {
            Scripts++;
            return Task.FromResult(sqlFile.EndsWith(PackEvidence.ControlsSql, StringComparison.Ordinal)
                ? $"C1\t1\t2026-12-15\nC9\tC1\t1\tdigest{Books}\nC9\tC2\t1\tb\nC9\tC3\t1\tc\nC9\tC4\t1\td\n"
                : "=== ACCOUNTING INVARIANTS ===\t1041\n1-UNBALANCED-VOUCHERS\t2\n1-DETAIL\t77\n2-ORPHAN-DETAILS\t0\n6-UNTENANTED-LEDGER-ROWS\tNULL\n" + (InvariantsComplete ? "=== END. ===\n" : ""));
        }
    }
}

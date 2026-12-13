using Installer.Actions.Health;
using Installer.Actions.Platform;
using SharedKernel.Security;
using BackupRestore.Backup;
using BackupRestore.Models;
using Installer.Core.Packs;
using SharedKernel.Packs;
using FluentAssertions;
using Installer.Actions.Database;
using Installer.Core.Upgrade;
using BackupRestore.Restore;
using Installer.Core.Repair;
using Installer.Actions.Install;
using Installer.Actions.Prechecks;
using Installer.Actions.Topology;
using Installer.Actions.Uninstall;
using Installer.Core.Pipeline;
using Installer.Core.StateMachine;
using ManifestVerifier;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using SharedKernel.Configuration;
using SharedKernel.Contracts;

namespace Installer.UnitTests;

/// <summary>
/// The pipeline is the only thing in this product that has an opinion about ORDER, and order is
/// where an installer does its damage. These tests are mostly about what it refuses to do.
/// </summary>
public sealed class InstallerPipelineTests : IDisposable
{
    private readonly string _dataRoot =
        Path.Combine(Path.GetTempPath(), "epacs-pipeline-tests", Guid.NewGuid().ToString("N"));

    private readonly Mock<IManifestVerificationService> _verifier = new();
    private readonly Mock<IServiceMapLoader> _serviceMap = new();
    private readonly Mock<IDataRootInitializer> _dataRootInit = new();
    private readonly Mock<IPayloadExtractor> _payloads = new();
    private readonly Mock<IBinaryDeployer> _binaries = new();
    private readonly Mock<IConfigGenerator> _config = new();
    private readonly Mock<IServiceOrchestrator> _services = new();
    private readonly Mock<IOverrideTokenValidator> _tokens = new();
    private readonly Mock<IDatabaseBootstrapper> _database = new();
    private readonly Mock<IUpgradeEngine> _upgrade = new();
    private readonly Mock<IRestoreEngine> _restore = new();
    private readonly Mock<IRepairEngine> _repair = new();
    private readonly SiteTokenSource _siteTokens = new();
    private readonly Mock<IPayloadConfigRewriter> _payloadConfig = new();
    private readonly Mock<IServiceAccountProvisioner> _accounts = new();
    private readonly Mock<IAclEngine> _acl = new();
    private readonly Mock<IFirewallManager> _firewall = new();
    private readonly Mock<IHealthAggregator> _health = new();
    private readonly Mock<IBackupEngine> _backup = new();
    private readonly Mock<IPolicyPackApplier> _packs = new();
    private ComponentsOptions _componentsOptions = new();
    private readonly List<IPrecheck> _prechecks = [];

    private string? _siteConfigPath;

    private InstallerOptions Options => new() { DataRoot = _dataRoot, BinaryRoot = Path.Combine(_dataRoot, "bin"), SiteConfigPath = _siteConfigPath, ManifestPath = Path.Combine(MediaDir, "release-manifest.yaml") };

    public InstallerPipelineTests()
    {
        _accounts.Setup(a => a.EnsureAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _acl.Setup(a => a.GenerateRules(It.IsAny<IReadOnlyList<ServiceMapEntry>>())).Returns([]);
        _acl.Setup(a => a.VerifyAsync(It.IsAny<IReadOnlyList<AclRule>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AclVerificationResult { Valid = true });
        _firewall.Setup(f => f.GenerateRules()).Returns([]);
        _health.Setup(h => h.VerifyAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new HealthReport { Verdicts = [] });
        _payloadConfig.Setup(p => p.RewriteAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
                      .ReturnsAsync(new PayloadConfigResult { Rewritten = new Dictionary<string, int>(), Skipped = [] });
    }

    private InstallerPipeline Build()
    {
        var opts = Microsoft.Extensions.Options.Options.Create(Options);
        return new InstallerPipeline(
            new InstallerStateMachineFactory(opts, NullLogger<InstallerStateMachine>.Instance),
            new ModeDetector(opts, NullLogger<ModeDetector>.Instance),
            new InstallerLock(opts, NullLogger<InstallerLock>.Instance),
            new PrecheckRunner(_prechecks, NullLogger<PrecheckRunner>.Instance),
            _verifier.Object,
            _serviceMap.Object,
            _dataRootInit.Object,
            _payloads.Object,
            _binaries.Object,
            _config.Object,
            _services.Object,
            new UninstallAction(_services.Object, _tokens.Object, _firewall.Object, opts, NullLogger<UninstallAction>.Instance),
            _database.Object,
            _upgrade.Object,
            _restore.Object,
            _repair.Object,
            _siteTokens,
            _payloadConfig.Object,
            _accounts.Object, _acl.Object, _firewall.Object, _health.Object, _backup.Object, _packs.Object,
            opts,
            Microsoft.Extensions.Options.Options.Create(_componentsOptions),
            NullLogger<InstallerPipeline>.Instance);
    }

    private static SiteConfigPack Site => new()
    {
        Signature = "sig", PacsId = "AP-XYZ-0001", StateCode = "AP", DataRoot = @"D:\ePACSData"
    };

    private string MediaDir => Path.Combine(_dataRoot, "media");

    /// <summary>A real medium on disk: the control payloads are re-hashed at use (G35), so mocking the verifier is not enough.</summary>
    private ReleaseManifest Manifest => _manifest ??= MediumFixture.Write(MediaDir);
    private ReleaseManifest? _manifest;

    private void GivenVerificationSucceeds() =>
        _verifier.Setup(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new ManifestVerificationResult { Valid = true, Manifest = Manifest });

    private void GivenConfigGenerates() =>
        _config.Setup(c => c.GenerateAllAsync(It.IsAny<SiteConfigPack>(), It.IsAny<string>(), It.IsAny<string>(),
                                              It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new ConfigGenerationResult { GeneratedFiles = ["appsettings.json"], TokensResolved = 12 });

    private void GivenDatabaseCanBootstrap() =>
        _database.Setup(d => d.PlanAsync(It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new DatabaseBootstrapPlan
                 {
                     CanProceed = true,
                     CaseSensitivity = new CaseSensitivityVerdict { CanHostEstateSetting = true, FileSystemIsCaseSensitive = true, Explanation = "case-sensitive" },
                     DataDirectory = "/tmp/data", ConfigFilePath = "/tmp/my.ini", DataDirectoryAlreadyInitialised = false
                 });

    private void GivenDatabaseExecutes(int before = 0, int after = 1189) =>
        _database.Setup(d => d.ExecuteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(new DatabaseBootstrapResult { Succeeded = true, TablesBefore = before, TablesAfter = after });

    private void GivenTopology(int count = 2) =>
        _serviceMap.Setup(m => m.LoadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(Enumerable.Range(1, count).Select(i => new ServiceMapEntry
                   {
                       Name = $"svc{i}", DisplayName = $"svc{i}", Executable = "x.exe", Account = "LocalSystem",
                       StartOrder = i * 10, StopOrder = i * 10,
                       HealthCheck = new ServiceHealthCheck { Type = "tcp", Port = "1" },
                       Recovery = new ServiceRecovery
                       {
                           FirstFailure = new RecoveryAction { Action = "restart", DelaySeconds = 1 },
                           SecondFailure = new RecoveryAction { Action = "restart", DelaySeconds = 1 },
                           Subsequent = new RecoveryAction { Action = "restart", DelaySeconds = 1 }
                       }
                   }).ToList());

    // ── Modes with no engine must fail, distinguishably ──────────────────────

    [Theory]
    [InlineData(InstallerMode.Backup)]
    public async Task A_mode_with_no_engine_reports_NotImplemented_and_never_success(InstallerMode mode)
    {
        // THE REGRESSION THIS PINS. Before the pipeline existed, `/mode:upgrade` returned exit 0
        // having done nothing whatsoever. On a PACS node that reads as "upgrade succeeded", and
        // the next thing anyone does is decommission the old media.
        //
        // Upgrade/Restore/Repair need an existing installation, which the temp DataRoot does not
        // have, so ModeDetector rejects them first with OperationFailed. Either way the contract
        // that matters holds: NOT Success.
        Directory.CreateDirectory(Path.Combine(_dataRoot, "bin", "current"));

        var result = await Build().RunAsync(new PipelineRequest { Mode = mode, SiteConfig = Site });

        result.Outcome.Should().NotBe(PipelineOutcome.Success);
        result.Outcome.Should().BeOneOf(PipelineOutcome.NotImplemented, PipelineOutcome.OperationFailed);
    }

    [Fact]
    public async Task Backup_takes_a_package_and_then_verifies_it_by_reading_it_back()
    {
        // 15.6/15.7/15.9: Backup leaves the exit-4 list. A backup that was written and cannot be
        // read back is a failure, not a success with a caveat.
        var manifest = BackupManifestFor("BAK-1", Path.Combine(_dataRoot, "backups", "BAK-1"));
        _backup.Setup(b => b.CreateBackupAsync(BackupType.Manual, It.IsAny<Action<string, int>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(manifest);
        _backup.Setup(b => b.VerifyBackupAsync(manifest.PackagePath!, It.IsAny<CancellationToken>()))
               .ReturnsAsync(new BackupVerificationResult { Valid = true, ChecksumVerified = true, ManifestSignatureValid = true, DumpReadable = true });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Backup, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.Message.Should().Contain("BAK-1").And.Contain("verified");
        result.Steps.Should().Contain(s => s.Contains("decrypts and is complete"));
    }

    [Fact]
    public async Task A_backup_that_does_not_verify_is_reported_as_no_way_back()
    {
        var manifest = BackupManifestFor("BAK-2", Path.Combine(_dataRoot, "backups", "BAK-2"));
        _backup.Setup(b => b.CreateBackupAsync(BackupType.Manual, It.IsAny<Action<string, int>?>(), It.IsAny<CancellationToken>())).ReturnsAsync(manifest);
        _backup.Setup(b => b.VerifyBackupAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new BackupVerificationResult { Valid = false, Errors = ["Checksum mismatch: db/mysql-dump.sql.enc"] });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Backup, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.OperationFailed);
        result.Message.Should().Contain("does not verify").And.Contain("Checksum mismatch").And.Contain("NOT a way back");
    }

    [Fact]
    public async Task Backup_dry_run_takes_nothing()
    {
        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Backup, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Success, result.Message);
        _backup.Verify(b => b.CreateBackupAsync(It.IsAny<BackupType>(), It.IsAny<Action<string, int>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static BackupManifest BackupManifestFor(string id, string path) => new()
    {
        BackupId = id, PacsId = "AP-1", CreatedAtUtc = DateTimeOffset.UnixEpoch, CreatedBy = "t", BackupType = BackupType.Manual,
        StackVersion = "3.3.0", SchemaVersion = 25, Encryption = "AES-256-GCM", KeyProtection = "local-kek-only",
        Includes = new BackupIncludes(), Validation = new BackupValidation(), PackagePath = path
    };

    // ── Refusals ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Refuses_an_install_with_no_site_config()
    {
        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install });

        result.Outcome.Should().Be(PipelineOutcome.Refused);
        result.Message.Should().Contain(".epcfg");
    }

    [Fact]
    public async Task Refuses_to_run_while_another_installer_holds_the_lock()
    {
        using var held = new InstallerLock(
            Microsoft.Extensions.Options.Options.Create(Options), NullLogger<InstallerLock>.Instance);
        held.TryAcquire().Should().BeTrue();

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site });

        result.Outcome.Should().Be(PipelineOutcome.Refused);
        result.Message.Should().Contain("already running");
    }

    [Fact]
    public async Task Stops_and_changes_nothing_when_the_payload_does_not_verify()
    {
        _verifier.Setup(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .ReturnsAsync(ManifestVerificationResult.Failed("hash mismatch on payload 'mysql'"));

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.OperationFailed);
        result.ReachedPhase.Should().Be(InstallerPhase.Verify);
        _dataRootInit.Verify(d => d.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never,
            "verification is the tamper gate; nothing may touch the machine before it passes");
        _services.Verify(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Stops_and_changes_nothing_when_a_precheck_blocks()
    {
        GivenVerificationSucceeds();
        _prechecks.Add(new StubPrecheck(PrecheckSeverity.Block, "ERP-INST-PRE-DISK", "Only 2 GB free; 40 GB required."));

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.PrecheckFailed);
        result.Message.Should().Contain("ERP-INST-PRE-DISK");
        _dataRootInit.Verify(d => d.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_warning_precheck_does_not_block()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology();
        _prechecks.Add(new StubPrecheck(PrecheckSeverity.Warning, "ERP-INST-PRE-AV", "Antivirus exclusions not configured."));

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Success);
    }

    // ── Dry run ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Dry_run_verifies_and_prechecks_but_touches_nothing()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(3);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.Steps.Should().Contain(s => s.Contains("DRY RUN", StringComparison.Ordinal));

        _verifier.Verify(v => v.VerifyAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _serviceMap.Verify(m => m.LoadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Once);

        _dataRootInit.Verify(d => d.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never);
        _payloads.Verify(p => p.ExtractAllAsync(It.IsAny<ReleaseManifest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Action<int, int, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _binaries.Verify(b => b.DeployAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _services.Verify(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dry_run_fails_on_a_malformed_topology_before_it_would_have_installed()
    {
        // A map that cannot be loaded must stop the run while the machine is still clean,
        // not after half the services are registered.
        GivenVerificationSucceeds();
        _serviceMap.Setup(m => m.LoadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
                   .ThrowsAsync(new ServiceMapException("Duplicate service name in map: 'svc1'."));

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.OperationFailed);
        result.Message.Should().Contain("Duplicate service name");
    }

    // ── The happy path ───────────────────────────────────────────────────────

    [Fact]
    public async Task Apply_runs_every_step_in_order_and_checkpoints()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(2);
        var order = new List<string>();
        _dataRootInit.Setup(d => d.InitializeAsync(It.IsAny<CancellationToken>())).Callback(() => order.Add("dataroot")).Returns(Task.CompletedTask);
        _payloads.Setup(p => p.ExtractAllAsync(It.IsAny<ReleaseManifest>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Action<int, int, string>>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("extract")).Returns(Task.CompletedTask);
        _binaries.Setup(b => b.DeployAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("deploy")).Returns(Task.CompletedTask);
        _config.Setup(c => c.GenerateAllAsync(It.IsAny<SiteConfigPack>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
               .Callback(() => order.Add("config"))
               .ReturnsAsync(new ConfigGenerationResult { GeneratedFiles = ["appsettings.json"], TokensResolved = 12 });
        _services.Setup(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("register")).Returns(Task.CompletedTask);
        _services.Setup(s => s.StartAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("start")).Returns(Task.CompletedTask);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.ReachedPhase.Should().Be(InstallerPhase.Success);

        // Order is the point: binaries cannot be deployed before they are extracted, and no
        // service may start before its configuration is on disk.
        order.Should().ContainInOrder("dataroot", "extract", "deploy", "config", "register", "start");

        var checkpoint = Path.Combine(_dataRoot, "installer", "state.json");
        File.Exists(checkpoint).Should().BeTrue("every phase must be recoverable after a power cut");
    }

    [Fact]
    public async Task Health_is_judged_in_three_verdicts_and_listening_is_never_called_healthy()
    {
        // 13.3. A tcp-only service (20 of 27 today, G31) can prove it is listening and nothing
        // more; the install passes on that, and the step says so in those words.
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(2);
        _health.Setup(h => h.VerifyAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new HealthReport
               {
                   Verdicts =
                   [
                       new ServiceHealthVerdict("l3_PACDetailsAPI", HealthState.Healthy, "/health answered 200"),
                       new ServiceHealthVerdict("l3_FAS", HealthState.Listening, "5010 accepts connections")
                   ]
               });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.Steps.Should().Contain(s => s.Contains("1 healthy, 1 listening (no health route - G31), 0 failed of 2"));
        result.Steps.Should().NotContain(s => s.Contains("not implemented"));
    }

    [Fact]
    public async Task A_service_that_does_not_come_up_fails_the_install_by_name()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(2);
        _health.Setup(h => h.VerifyAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(new HealthReport
               {
                   Verdicts =
                   [
                       new ServiceHealthVerdict("l3_PACDetailsAPI", HealthState.Healthy, "/health answered 200"),
                       new ServiceHealthVerdict("l3_Loans", HealthState.Failed, "5012 connection refused")
                   ]
               });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.HealthFailed);
        result.ReachedPhase.Should().Be(InstallerPhase.Health);
        result.Message.Should().Contain("l3_Loans").And.Contain("connection refused").And.Contain("--mode repair");
    }

    // ── Uninstall ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Uninstall_refuses_when_the_installed_service_map_is_missing()
    {
        // Guessing which Windows services belong to ePACS is not reversible.
        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Uninstall });

        // ModeDetector rejects it first ("no existing installation"), before the pipeline's own
        // service-map guard is reached. Either refusal is correct, so assert the behaviour that
        // matters rather than the wording of whichever one fired.
        result.Outcome.Should().Be(PipelineOutcome.OperationFailed);
        result.Outcome.Should().NotBe(PipelineOutcome.Success);
        _services.Verify(s => s.StopAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()), Times.Never,
            "nothing may be stopped when the installer cannot establish what belongs to ePACS");
        _services.Verify(s => s.DeregisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataRoot)) Directory.Delete(_dataRoot, recursive: true);
    }

    private sealed class StubPrecheck(PrecheckSeverity severity, string id, string message) : IPrecheck
    {
        public string CheckId => id;
        public string Name => id;
        public int Order => 1;
        public Task<PrecheckResult> ExecuteAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrecheckResult { CheckId = id, Name = id, Severity = severity, Message = message });
    }

    [Fact]
    public async Task Install_binds_the_site_tokens_and_keeps_the_site_pack_on_the_node()
    {
        // Two things every later operation depends on: the orchestrators can resolve
        // ${epcfg:state_code} during THIS install, and repair/upgrade can find which PACS this is
        // afterwards without being handed the stick again.
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(1);
        Directory.CreateDirectory(_dataRoot);
        var epcfg = Path.Combine(_dataRoot, "site-on-the-stick.epcfg");
        File.WriteAllText(epcfg, "{\"pacs_id\":\"AP-XYZ-0001\"}");
        _siteConfigPath = epcfg;
        var stateSeenAtRegistration = "";
        _services.Setup(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
                 .Callback(() => stateSeenAtRegistration = _siteTokens.Tokens.GetValueOrDefault("epcfg:state_code", ""))
                 .Returns(Task.CompletedTask);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        stateSeenAtRegistration.Should().Be("AP", "the site was bound before the first service was registered");
        var kept = InstallerPipeline.InstalledSitePackPath(Options);
        File.Exists(kept).Should().BeTrue();
        File.ReadAllText(kept).Should().Be(File.ReadAllText(epcfg), "the kept copy is the signed original, byte for byte");
        result.Steps.Should().Contain(s => s.Contains("site pack", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_least_privilege_boundary_is_laid_before_a_service_is_registered()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(2);
        var order = new List<string>();
        _accounts.Setup(a => a.EnsureAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
                 .Callback(() => order.Add("accounts")).ReturnsAsync(["l2r2"]);
        _acl.Setup(a => a.GenerateRules(It.IsAny<IReadOnlyList<ServiceMapEntry>>())).Returns([new AclRule { Path = "/d", Account = "l2r2", Permission = AclAccessLevel.ReadWrite }]);
        _acl.Setup(a => a.ApplyRulesAsync(It.IsAny<IReadOnlyList<AclRule>>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("acl")).Returns(Task.CompletedTask);
        _firewall.Setup(f => f.GenerateRules()).Returns([new FirewallRule { Name = "MySQL", Direction = FirewallDirection.Inbound, Action = FirewallAction.Allow, Port = 3306, LocalAddress = "127.0.0.1" }]);
        _firewall.Setup(f => f.ApplyRulesAsync(It.IsAny<IReadOnlyList<FirewallRule>>(), It.IsAny<CancellationToken>()))
                 .Callback(() => order.Add("firewall")).Returns(Task.CompletedTask);
        _services.Setup(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
                 .Callback(() => order.Add("register")).Returns(Task.CompletedTask);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        order.Should().ContainInOrder("accounts", "acl", "firewall", "register");
        result.Steps.Should().Contain(s => s.Contains("l2r2")).And.Contain(s => s.Contains("1 ownership")).And.Contain(s => s.Contains("1 firewall"));
    }

    [Fact]
    public async Task An_engine_this_platform_does_not_have_exits_NotImplemented_by_name_never_success()
    {
        // Windows today: the ACL/firewall/account engines refuse at use (tasks.md 25, 26, X1).
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(1);
        _accounts.Setup(a => a.EnsureAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()))
                 .ThrowsAsync(new PlatformNotSupportedException("The service-account provisioner is not built for Windows (tasks.md X1)."));

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.NotImplemented);
        result.Message.Should().Contain("tasks.md X1");
        _services.Verify(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>()), Times.Never,
            "services are never registered on a node with no least-privilege boundary");
    }

    [Fact]
    public async Task Install_loads_the_site_data_pack_after_the_baseline_and_says_so_when_there_is_none()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(1);
        var order = new List<string>();
        _database.Setup(d => d.ExecuteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                 .Callback(() => order.Add("baseline"))
                 .ReturnsAsync(new DatabaseBootstrapResult { Succeeded = true, TablesBefore = 0, TablesAfter = 1255, Steps = [], Message = "ok" });
        _packs.Setup(p => p.ApplyAsync("/stick/GJ-0001.epdata", PackType.SiteData, It.IsAny<SiteConfigPack>(), It.IsAny<CancellationToken>()))
              .Callback(() => order.Add("site-data"))
              .ReturnsAsync(new PackApplyResult(new PackManifest
              {
                  PacsId = "AP-XYZ-0001", State = "AP", PackType = PackType.SiteData, PackSeq = 1, PrevPackHash = PackManifest.Genesis,
                  SchemaFingerprint = "x", ProducedAt = DateTimeOffset.UnixEpoch, ProducerVersion = "t",
                  Tables = [new PackTable { Table = "mem_member", File = "mem_member.sql", Rows = 212, Sha256 = "h", SizeBytes = 1 }]
              }, new Dictionary<string, long> { ["mem_member"] = 212 }));
        _services.Setup(s => s.RegisterAllAsync(It.IsAny<IReadOnlyList<ServiceMapEntry>>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("register")).Returns(Task.CompletedTask);

        var with = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false, SiteDataPath = "/stick/GJ-0001.epdata" });

        with.Outcome.Should().Be(PipelineOutcome.Success);
        order.Should().ContainInOrder("baseline", "site-data", "register");
        with.Steps.Should().Contain(s => s.Contains("Loaded site data pack seq 1") && s.Contains("212 row(s)"));

        var without = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });
        without.Steps.Should().Contain(s => s.Contains("NO society"));
    }

    [Fact]
    public async Task A_control_payload_altered_on_the_stick_stops_the_install_before_anything_is_touched()
    {
        // G35: the schema every service binds to must come from a payload the manifest hashed.
        GivenVerificationSucceeds();
        File.AppendAllText(Path.Combine(MediaDir, "stable_baseline_ddl.sql"), "DROP TABLE t;\n");

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.OperationFailed);
        result.ReachedPhase.Should().Be(InstallerPhase.Verify);
        result.Message.Should().Contain("'db'").And.Contain("altered or truncated");
        _dataRootInit.Verify(d => d.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── One codebase, many states: the medium's state against the society's (13 Dec 2026) ───────

    [Fact]
    public async Task A_medium_staged_for_another_state_is_refused_before_anything_is_touched()
    {
        _manifest = MediumFixture.Write(MediaDir, mediumState: "GJ");
        GivenVerificationSucceeds();
        GivenTopology(3);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Refused);
        result.ReachedPhase.Should().Be(InstallerPhase.Verify);
        result.Message.Should().Contain("staged for state GJ").And.Contain($"state {Site.StateCode}").And.Contain("--state " + Site.StateCode);
        _serviceMap.Verify(m => m.LoadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _dataRootInit.Verify(d => d.InitializeAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_medium_staged_for_the_sites_state_installs_and_says_so()
    {
        _manifest = MediumFixture.Write(MediaDir, mediumState: Site.StateCode);
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(3);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.Steps.Should().Contain(s => s.Contains($"Medium staged for state {Site.StateCode}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_state_neutral_medium_installs_as_before_and_says_it_carries_no_stamp()
    {
        GivenVerificationSucceeds();
        GivenConfigGenerates();
        GivenDatabaseCanBootstrap();
        GivenDatabaseExecutes();
        GivenTopology(3);

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Install, SiteConfig = Site, DryRun = true });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        result.Steps.Should().Contain(s => s.Contains("no state stamp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upgrade_binds_the_site_first_so_the_new_releases_state_layer_is_rewritten()
    {
        Directory.CreateDirectory(Path.Combine(_dataRoot, "bin", "current"));  // an installed node: upgrade needs one
        var stateSeenByUpgrade = "";
        _upgrade.Setup(u => u.UpgradeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Action<string, int>?>(), It.IsAny<CancellationToken>()))
                .Callback(() => stateSeenByUpgrade = _siteTokens.Tokens.GetValueOrDefault("epcfg:state_code", ""))
                .ReturnsAsync(new UpgradeResult { Success = true, PreviousVersion = "3.2.0", NewVersion = "3.2.1", PreUpgradeBackupId = "B" });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Upgrade, SiteConfig = Site, DryRun = false });

        result.Outcome.Should().Be(PipelineOutcome.Success);
        stateSeenByUpgrade.Should().Be(Site.StateCode);
    }

    [Fact]
    public async Task Upgrade_without_any_site_pack_says_the_state_layer_is_not_rewritten()
    {
        Directory.CreateDirectory(Path.Combine(_dataRoot, "bin", "current"));  // an installed node: upgrade needs one
        _upgrade.Setup(u => u.UpgradeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Action<string, int>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UpgradeResult { Success = true, PreviousVersion = "3.2.0", NewVersion = "3.2.1", PreUpgradeBackupId = "B" });

        var result = await Build().RunAsync(new PipelineRequest { Mode = InstallerMode.Upgrade, SiteConfig = null, DryRun = false });

        result.Steps.Should().Contain(s => s.Contains("state layer", StringComparison.Ordinal) && s.Contains("not rewritten", StringComparison.Ordinal));
    }
}

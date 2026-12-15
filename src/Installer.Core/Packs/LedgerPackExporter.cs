using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Installer.Actions.Install;
using Installer.Core.Schema;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel.Configuration;
using SharedKernel.Contracts;
using SharedKernel.Packs;
using SharedKernel.Security;

namespace Installer.Core.Packs;

public interface ILedgerPackExporter
{
    /// <summary>Cuts the next ledger pack for this society into the outbound directory and advances the ledger. Returns its directory and manifest.</summary>
    Task<(string Directory, PackManifest Manifest)> ExportAsync(SiteConfigPack site, CancellationToken cancellationToken = default);
}

/// <summary>
/// Sync v0, outbound (ADR-0011). A ledger pack is a whole, consistent snapshot of the society's
/// scope: every table the classification marks as the society's own, restricted to this
/// society's rows, as idempotent <c>REPLACE</c> statements — so applying a pack twice, or
/// applying pack N after pack N+1 was lost and re-cut, lands the same rows. The GTID position at
/// snapshot time is recorded as the watermark, which is what a future incremental (binlog) v1
/// would cut from; v0 does not need it to be correct, only to be honest.
///
/// Empty tables are counted and skipped (a society touches perhaps a tenth of the 806 tables),
/// so a pack is minutes, not hours. Counts are taken from the database, not from the dump, so
/// what the manifest says is what was there.
/// </summary>
public sealed class LedgerPackExporter : ILedgerPackExporter
{
    private readonly IMySqlAccess _mysql;
    private readonly ISchemaFingerprinter _fingerprinter;
    private readonly IOptions<PacksOptions> _packs;
    private readonly IOptions<InstallerOptions> _installer;
    private readonly IOptions<ServicesOptions> _services;
    private readonly ILogger<LedgerPackExporter> _logger;
    private readonly IIdBlockEngine? _blocks;
    private readonly IPackEvidence? _evidence;
    private readonly ISecretStore? _secrets;

    public LedgerPackExporter(
        IMySqlAccess mysql,
        ISchemaFingerprinter fingerprinter,
        IOptions<PacksOptions> packs,
        IOptions<InstallerOptions> installer,
        IOptions<ServicesOptions> services,
        ILogger<LedgerPackExporter> logger,
        IIdBlockEngine? blocks = null,
        IPackEvidence? evidence = null,
        ISecretStore? secrets = null)
    {
        _secrets = secrets;
        _blocks = blocks;
        _evidence = evidence;
        _mysql = mysql;
        _fingerprinter = fingerprinter;
        _packs = packs;
        _installer = installer;
        _services = services;
        _logger = logger;
    }

    public async Task<(string Directory, PackManifest Manifest)> ExportAsync(SiteConfigPack site, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(site);
        var o = _packs.Value;
        var tokens = InstallerTokenMap.Merge(InstallerTokenMap.BuildInfrastructure(_installer.Value, _services.Value), InstallerTokenMap.BuildSite(site));
        string Resolve(string s) => InstallerTokenMap.Resolve(s, tokens, "Packs option").Replace('\\', '/');

        var classification = await TableClassification.LoadAsync(Resolve(o.ClassificationPath), cancellationToken);
        var ledger = new PackLedger(Resolve(o.LedgerPath));
        var state = await ledger.LoadAsync(cancellationToken);
        var cursor = PackLedger.NextProduced(state, PackType.Ledger);
        var seq = cursor.LastSeq + 1;
        var packId = $"{site.PacsId}-L-{seq.ToString("D6", CultureInfo.InvariantCulture)}";
        var directory = Path.Combine(Resolve(o.Root), "outbound", packId);
        var evidence = _evidence is { Enabled: true } ? _evidence : null;

        // Before anything is cut: a row numbered outside the node's blocks must never reach the state,
        // where the same id belongs to another society (D-OFF-1).
        IReadOnlyList<IdBlockUsage> usage = _blocks is { Enabled: true } ? await _blocks.EnsureAsync(site, cancellationToken) : [];
        if (usage.FirstOrDefault(u => u.Overflow) is { } outside)
        {
            throw new PackException(PackRefusal.IdBlocks,
                $"{outside.Table} has rows numbered up to {outside.NextId - 1}, past the end of its id block ({outside.Hi}). The pack is not written.");
        }

        var fingerprint = await _fingerprinter.CaptureAsync(await _mysql.ConnectionStringAsync(cancellationToken), _mysql.DatabaseName, cancellationToken);
        var absent = new List<string>();
        var tables = new List<KeyValuePair<string, string>>();
        foreach (var entry in classification.Society.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (evidence is not null && RebuiltAtTheState.Contains(entry.Key))
            {
                continue;
            }

            if (fingerprint.Tables.ContainsKey(entry.Key.ToLowerInvariant()))
            {
                tables.Add(entry);
                continue;
            }

            // Classified but not in this database: the classification is newer than the node's
            // schema. Stated in the log; the schema fingerprint in the manifest is what the state
            // will refuse on if it matters.
            LogEvents.PackTableAbsent(_logger, entry.Key);
            absent.Add(entry.Key);
        }

        var attempts = evidence?.Attempts ?? 1;
        for (var attempt = 1; ; attempt++)
        {
            if (Directory.Exists(directory))
            {
                // A previous attempt died between writing and recording, or the books moved under
                // it. Cut it again from scratch: the snapshot is whole, so the re-cut supersedes
                // anything half-written.
                Directory.Delete(directory, recursive: true);
            }

            Directory.CreateDirectory(Path.Combine(directory, PackEnvelope.DataDirectory));
            var today = DateOnly.FromDateTime(DateTime.Now);
            var controls = evidence is null ? null : await evidence.ControlsAsync(site.PacsId, today, cancellationToken);
            var watermarkFrom = await _mysql.WatermarkAsync(cancellationToken);
            var (counts, empty) = await CutAsync(tables, site.PacsId, directory, cancellationToken);
            var watermarkTo = await _mysql.WatermarkAsync(cancellationToken);

            List<string>? attachments = null;
            if (evidence is not null)
            {
                // Each table is its own transaction, so a posting during the cut can put the voucher
                // in one file and its account in the next. Counts and totals are read again: if
                // anything moved, the pack is cut again, and if it keeps moving none is written.
                var moved = await MovedAsync(evidence, controls!, tables, counts, site.PacsId, today, cancellationToken);
                if (moved is not null)
                {
                    if (attempt >= attempts)
                    {
                        Directory.Delete(directory, recursive: true);
                        throw new InvalidOperationException($"The books kept moving while {packId} was cut ({moved}; {attempts} attempt(s)). No pack was written; the next one is tried shortly.");
                    }

                    LogEvents.LedgerPackMoved(_logger, attempt, attempts, moved);
                    continue;
                }

                attachments = await WriteChecksAsync(directory, controls!, await evidence.InvariantsAsync(site.PacsId, cancellationToken), await ColumnsAsync(counts.Keys, cancellationToken), cancellationToken);
            }

            var manifest = new PackManifest
            {
                PacsId = site.PacsId,
                State = site.StateCode,
                PackType = PackType.Ledger,
                PackSeq = seq,
                PrevPackHash = cursor.LastHash,
                WatermarkFrom = watermarkFrom,
                WatermarkTo = watermarkTo,
                SchemaFingerprint = fingerprint.FingerprintHash,
                ProducedAt = DateTimeOffset.UtcNow,
                ProducerVersion = o.ProducerVersion,
                Tables = [],
                EmptyTables = evidence is null ? null : empty,
                AbsentTables = evidence is null ? null : absent,
                ClassificationSha256 = evidence is null ? null : await Sha256Async(Resolve(o.ClassificationPath), cancellationToken),
                IdBlockRequests = Requests(usage)
            };

            return await SealAsync(directory, packId, manifest, counts, empty.Count, attachments, ledger, state, o, Resolve, cancellationToken);
        }
    }

    /// <summary>The analytics snapshot is rebuilt at the state from the rows themselves (D-OFF-5); sending it would overwrite what the state built.</summary>
    private static readonly HashSet<string> RebuiltAtTheState = new(StringComparer.OrdinalIgnoreCase) { "bdp_factsnapshot", "bdp_snapshotrun" };

    private async Task<(Dictionary<string, long> Counts, List<string> Empty)> CutAsync(
        List<KeyValuePair<string, string>> tables, string pacsId, string directory, CancellationToken ct)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var empty = new List<string>();
        foreach (var (table, column) in tables)
        {
            ct.ThrowIfCancellationRequested();
            var rows = await _mysql.CountAsync(table, column, pacsId, ct);
            if (rows == 0)
            {
                empty.Add(table);
                continue;
            }

            await _mysql.DumpRowsAsync(table, column, pacsId, Path.Combine(directory, PackEnvelope.DataDirectory, table + ".sql"), ct);
            counts[table] = rows;
        }

        return (counts, empty);
    }

    private async Task<string?> MovedAsync(
        IPackEvidence evidence, SocietyControls before, List<KeyValuePair<string, string>> tables, Dictionary<string, long> counts,
        string pacsId, DateOnly today, CancellationToken ct)
    {
        var after = await evidence.ControlsAsync(pacsId, today, ct);
        var section = before.Digests.Keys.FirstOrDefault(k => before.Digests[k] != after.Digests.GetValueOrDefault(k));
        if (section is not null)
        {
            return $"control totals {section}";
        }

        foreach (var (table, column) in tables)
        {
            var now = await _mysql.CountAsync(table, column, pacsId, ct);
            if (now != counts.GetValueOrDefault(table))
            {
                return $"{table}: {counts.GetValueOrDefault(table)} row(s) when cut, {now} after";
            }
        }

        return null;
    }

    private async Task<List<string>> WriteChecksAsync(string directory, SocietyControls controls, SocietyInvariants invariants, SortedDictionary<string, List<PackColumn>> columns, CancellationToken ct)
    {
        var checks = Path.Combine(directory, PackEnvelope.ChecksDirectory);
        Directory.CreateDirectory(checks);
        await File.WriteAllBytesAsync(Path.Combine(checks, PackEvidence.ControlsFile), JsonSerializer.SerializeToUtf8Bytes(controls, PackEvidence.Json), ct);
        await File.WriteAllBytesAsync(Path.Combine(checks, PackEvidence.ColumnsFile), JsonSerializer.SerializeToUtf8Bytes(columns, PackEvidence.Json), ct);
        var report = JsonSerializer.SerializeToUtf8Bytes(invariants, PackEvidence.Json);
        await File.WriteAllBytesAsync(Path.Combine(checks, PackEvidence.InvariantsFile), report, ct);

        // And where the support bundle picks it up: the pack's copy may be encrypted to the state.
        var logs = Path.Combine(_installer.Value.DataRoot, "logs", "sync");
        Directory.CreateDirectory(logs);
        await File.WriteAllBytesAsync(Path.Combine(logs, PackEvidence.InvariantsFile), report, ct);
        return [PackEvidence.ControlsFile, PackEvidence.InvariantsFile, PackEvidence.ColumnsFile];
    }

    /// <summary>
    /// What each column was on the node. The state stages the rows in these types and compares them with what its own
    /// tables hold after the load, so a column that is narrower, rounded or in another place there is found and not stored.
    /// </summary>
    private async Task<SortedDictionary<string, List<PackColumn>>> ColumnsAsync(IEnumerable<string> tables, CancellationToken ct)
    {
        var wanted = tables.ToDictionary(t => t, t => t, StringComparer.OrdinalIgnoreCase);
        var result = new SortedDictionary<string, List<PackColumn>>(StringComparer.Ordinal);
        foreach (var row in await _mysql.QueryAsync(
                     "SELECT TABLE_NAME, COLUMN_NAME, COLUMN_TYPE FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() " +
                     "AND EXTRA NOT LIKE '%VIRTUAL GENERATED%' AND EXTRA NOT LIKE '%STORED GENERATED%' ORDER BY TABLE_NAME, ORDINAL_POSITION", ct))
        {
            if (wanted.TryGetValue(row[0]!, out var name))
            {
                if (!result.TryGetValue(name, out var list))
                {
                    result[name] = list = [];
                }

                list.Add(new PackColumn(row[1]!, row[2]!));
            }
        }

        return result;
    }

    private List<IdBlockRequest>? Requests(IReadOnlyList<IdBlockUsage> usage)
    {
        var due = usage.Where(u => _blocks!.NeedsMore(u))
            .Select(u => new IdBlockRequest { Table = u.Table, UsedPercent = u.UsedPercent, NextId = u.NextId, Hi = u.Hi }).ToList();
        return due.Count == 0 ? null : due;
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct)).ToLowerInvariant();
    }

    private async Task<(string Directory, PackManifest Manifest)> SealAsync(
        string directory, string packId, PackManifest manifest, Dictionary<string, long> counts, long skipped, List<string>? attachments,
        PackLedger ledger, PackLedger.State state, PacksOptions o, Func<string, string> resolve, CancellationToken cancellationToken)
    {
        using var signer = await SiteSignerAsync(o, cancellationToken);
        var recipient = string.IsNullOrWhiteSpace(o.RecipientPublicKeyPath) ? null : await File.ReadAllTextAsync(resolve(o.RecipientPublicKeyPath), cancellationToken);
        var written = await PackEnvelope.WriteAsync(directory, manifest, counts, signer?.Signer, recipient, attachments, cancellationToken);

        var hash = await PackEnvelope.ManifestHashAsync(directory, cancellationToken);
        PackLedger.RecordProduced(state, PackType.Ledger, manifest.PackSeq, hash, packId);
        await ledger.SaveAsync(state, cancellationToken);

        var totalRows = counts.Values.Sum();
        var signing = signer is null ? "UNSIGNED" : "signed";
        var encryptionState = recipient is null ? "clear" : "encrypted";
        LogEvents.LedgerPackCut(_logger, packId, counts.Count, totalRows, skipped, signing, encryptionState);
        return (directory, written);
    }

    /// <summary>The site's signing key, when it has one. A pack without a signature says so, loudly, and the state refuses it.</summary>
    private async Task<SiteSigner?> SiteSignerAsync(PacksOptions o, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(o.SigningPfxPath))
        {
            LogEvents.LedgerPackUnsigned(_logger, "Packs:SigningPfxPath is not set");
            return null;
        }

        var cert = await SiteKey.OpenAsync(o.SigningPfxPath, o, _secrets, ct);
        return new SiteSigner(cert);
    }

    private sealed class SiteSigner : IDisposable
    {
        private readonly X509Certificate2 _cert;

        public SiteSigner(X509Certificate2 cert)
        {
            _cert = cert;
            Signer = new CmsCodeSigner(() => _cert);
        }

        public ICodeSigner Signer { get; }

        public void Dispose() => _cert.Dispose();
    }
}

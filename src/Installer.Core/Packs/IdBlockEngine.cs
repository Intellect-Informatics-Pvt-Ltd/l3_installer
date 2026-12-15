using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Installer.Actions.Install;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel.Configuration;
using SharedKernel.Contracts;
using SharedKernel.Packs;

namespace Installer.Core.Packs;

/// <summary>How far one table has gone through its current block. <see cref="Overflow"/>: rows were numbered outside every block.</summary>
public sealed record IdBlockUsage(string Table, long NextId, long Lo, long Hi, int UsedPercent, bool HasNextBlock, bool Overflow);

public interface IIdBlockEngine
{
    bool Enabled { get; }

    /// <summary>Records the blocks a verified pack carries, beside those already held, and moves the counters.</summary>
    Task ImposeAsync(SiteConfigPack site, PackManifest manifest, CancellationToken cancellationToken = default);

    /// <summary>Puts every counter inside its block and returns how much of each is used. Safe to run at any time.</summary>
    Task<IReadOnlyList<IdBlockUsage>> EnsureAsync(SiteConfigPack site, CancellationToken cancellationToken = default);

    /// <summary>Whether the state should be asked for a further block for this table now.</summary>
    bool NeedsMore(IdBlockUsage usage);
}

/// <summary>
/// The node's half of D-OFF-1. The state reserved a range of ids per table and moved its own
/// counter past it; this engine makes the node number inside that range and nowhere else.
///
/// The blocks live in <c>&lt;DataRoot&gt;/sync/id-blocks.json</c>, not in the database: a database
/// restored from a backup comes back with old counters, and the file is what they are checked
/// against at the next sweep. They arrive only in a pack whose signature verified.
///
/// Stopping is done with a trigger that refuses the insert and names the table. There is no other
/// way to bound AUTO_INCREMENT in MySQL, and passing the end of a block means using ids the state
/// has already given to other societies. The trigger exists only while a table is out of ids.
/// </summary>
public sealed class IdBlockEngine : IIdBlockEngine
{
    private const string StopTriggerPrefix = "sync_full_";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IMySqlAccess _mysql;
    private readonly IOptions<OfflineNodeOptions> _options;
    private readonly IOptions<PacksOptions> _packs;
    private readonly IOptions<InstallerOptions> _installer;
    private readonly IOptions<ServicesOptions> _services;
    private readonly ILogger<IdBlockEngine> _logger;

    public IdBlockEngine(
        IMySqlAccess mysql, IOptions<OfflineNodeOptions> options, IOptions<PacksOptions> packs,
        IOptions<InstallerOptions> installer, IOptions<ServicesOptions> services, ILogger<IdBlockEngine> logger)
    {
        _mysql = mysql;
        _options = options;
        _packs = packs;
        _installer = installer;
        _services = services;
        _logger = logger;
    }

    public bool Enabled => _options.Value.IdBlocks;

    public bool NeedsMore(IdBlockUsage usage)
    {
        ArgumentNullException.ThrowIfNull(usage);
        return !usage.HasNextBlock && usage.UsedPercent >= _options.Value.IdBlockWarnPercent;
    }

    private string StorePath => Path.Combine(_installer.Value.DataRoot, "sync", "id-blocks.json");

    public async Task ImposeAsync(SiteConfigPack site, PackManifest manifest, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var offered = manifest.IdBlocks ?? [];
        if (!Enabled)
        {
            if (offered.Count > 0)
            {
                throw new PackException(PackRefusal.IdBlocks,
                    $"The pack carries {offered.Count} id block(s) reserved by the state, but OfflineNode:IdBlocks is off on this node. Ignoring them would " +
                    "number this society's new rows with ids the state gives to other societies. Switch it on, or ask the state for a pack without blocks.");
            }

            return;
        }

        if (manifest.PackType == PackType.SiteData && offered.Count == 0)
        {
            throw new PackException(PackRefusal.IdBlocks,
                "OfflineNode:IdBlocks is on but the site data pack carries no id blocks. At the state: ops/l2r2 offline reserve, then cut the pack again.");
        }

        if (offered.Count == 0)
        {
            return;
        }

        var bad = offered.FirstOrDefault(b => b.Lo < 1 || b.Hi < b.Lo);
        if (bad is not null)
        {
            throw new PackException(PackRefusal.IdBlocks, $"The id block for {bad.Table} is not a range: {bad.Lo} to {bad.Hi}.");
        }

        // A new society on this machine starts clean; a policy pack adds to what is held.
        var held = manifest.PackType == PackType.SiteData ? [] : await LoadAsync(cancellationToken);
        var merged = held.Concat(offered).Distinct().OrderBy(b => b.Table, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.Lo).ToList();
        for (var i = 1; i < merged.Count; i++)
        {
            if (string.Equals(merged[i].Table, merged[i - 1].Table, StringComparison.OrdinalIgnoreCase) && merged[i].Lo <= merged[i - 1].Hi)
            {
                throw new PackException(PackRefusal.IdBlocks, $"Two id blocks for {merged[i].Table} overlap ({merged[i - 1].Lo}-{merged[i - 1].Hi} and {merged[i].Lo}-{merged[i].Hi}).");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(StorePath)!);
        var temp = StorePath + ".tmp";
        await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(merged, Json), cancellationToken);
        File.Move(temp, StorePath, overwrite: true);
        await EnsureAsync(site, cancellationToken);
    }

    public async Task<IReadOnlyList<IdBlockUsage>> EnsureAsync(SiteConfigPack site, CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            return [];
        }

        var blocks = (await LoadAsync(cancellationToken)).ToLookup(b => b.Table, StringComparer.OrdinalIgnoreCase);
        if (blocks.Count == 0)
        {
            throw new PackException(PackRefusal.IdBlocks, $"OfflineNode:IdBlocks is on but this node holds no id blocks ({StorePath}). Its new rows would take ids the state uses.");
        }

        var tokens = InstallerTokenMap.Merge(InstallerTokenMap.BuildInfrastructure(_installer.Value, _services.Value), InstallerTokenMap.BuildSite(site));
        var classification = await TableClassification.LoadAsync(
            InstallerTokenMap.Resolve(_packs.Value.ClassificationPath, tokens, "Packs:ClassificationPath").Replace('\\', '/'), cancellationToken);

        var counters = (await _mysql.QueryAsync(CountersSql, cancellationToken))
            .Where(r => classification.Society.ContainsKey(r[0]!))
            .Select(r => (Table: r[0]!, Next: long.Parse(r[1]!, CultureInfo.InvariantCulture)))
            .ToList();
        var without = counters.Where(c => !blocks.Contains(c.Table)).Select(c => c.Table).ToList();
        if (without.Count > 0)
        {
            throw new PackException(PackRefusal.IdBlocks,
                $"{without.Count} society table(s) number their rows but have no id block, e.g. {string.Join(", ", without.Take(5))}. The state's reservation and this node's schema differ.");
        }

        var stopped = (await _mysql.QueryAsync(StopTriggersSql, cancellationToken)).Select(r => r[0]!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usage = new List<IdBlockUsage>();
        foreach (var (table, next) in counters)
        {
            cancellationToken.ThrowIfCancellationRequested();
            usage.Add(await EnsureTableAsync(table, next, [.. blocks[table].OrderBy(b => b.Lo)], stopped, cancellationToken));
        }

        return usage;
    }

    private async Task<IdBlockUsage> EnsureTableAsync(string table, long next, List<IdBlock> blocks, HashSet<string> stopped, CancellationToken ct)
    {
        var o = _options.Value;
        // The block in use is the first whose end the counter has not passed.
        var i = blocks.FindIndex(b => next <= b.Hi);
        var before = i < 0 ? blocks[^1] : i == 0 ? null : blocks[i - 1];
        if (before is not null && (i < 0 || next < blocks[i].Lo))
        {
            // The counter has left a block. One past the end means the block was used exactly.
            // Further means rows took ids the state had given out: the counter is left where it is,
            // so this stays visible, the table is stopped, and no pack leaves until it is dealt with.
            var overflow = next > before.Hi + 1;
            if (overflow || i < 0)
            {
                await StopAsync(table, stopped, ct);
                if (overflow)
                {
                    LogEvents.IdBlockOverflow(_logger, table, next, before.Hi);
                }

                return new IdBlockUsage(table, next, before.Lo, before.Hi, 100, false, overflow);
            }
        }

        // A block at its stop line gives way to the next as soon as there is one: between two sweeps
        // the counter could otherwise run off its end.
        if (i < blocks.Count - 1 && Percent(next, blocks[i]) >= o.IdBlockStopPercent)
        {
            i++;
        }

        var block = blocks[i];
        if (next < block.Lo)
        {
            await _mysql.ExecuteAsync($"ALTER TABLE `{table}` AUTO_INCREMENT = {block.Lo.ToString(CultureInfo.InvariantCulture)}", ct);
            next = block.Lo;
        }

        var used = Percent(next, block);
        var more = i < blocks.Count - 1;
        if (used >= o.IdBlockStopPercent && !more)
        {
            await StopAsync(table, stopped, ct);
        }
        else if (stopped.Contains(TriggerName(table)))
        {
            await _mysql.ExecuteAsync($"DROP TRIGGER IF EXISTS `{TriggerName(table)}`", ct);
            LogEvents.IdBlockResumed(_logger, table, block.Lo, block.Hi);
        }

        if (used >= o.IdBlockWarnPercent && !more)
        {
            LogEvents.IdBlockNearlyUsed(_logger, table, used, next, block.Hi);
        }

        return new IdBlockUsage(table, next, block.Lo, block.Hi, used, more, false);
    }

    private async Task StopAsync(string table, HashSet<string> stopped, CancellationToken ct)
    {
        var name = TriggerName(table);
        if (stopped.Contains(name))
        {
            return;
        }

        await _mysql.ExecuteAsync(
            $"CREATE TRIGGER `{name}` BEFORE INSERT ON `{table}` FOR EACH ROW SIGNAL SQLSTATE '45000' " +
            $"SET MESSAGE_TEXT = 'No ids left for {table} on this offline node. Apply the policy pack with the next id block.'", ct);
        LogEvents.IdBlockStopped(_logger, table);
    }

    /// <summary>MySQL limits a trigger name to 64 characters and some table names are close to it.</summary>
    private static string TriggerName(string table) =>
        StopTriggerPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(table.ToLowerInvariant())))[..16].ToLowerInvariant();

    private static int Percent(long next, IdBlock b) =>
        next <= b.Lo ? 0 : (int)Math.Min(100, (decimal)(next - b.Lo) * 100 / ((decimal)b.Hi - b.Lo + 1));

    private async Task<List<IdBlock>> LoadAsync(CancellationToken ct) =>
        File.Exists(StorePath) ? JsonSerializer.Deserialize<List<IdBlock>>(await File.ReadAllTextAsync(StorePath, ct)) ?? [] : [];

    private string CountersSql =>
        "SET SESSION information_schema_stats_expiry = 0; " +
        "SELECT c.TABLE_NAME, IFNULL(t.AUTO_INCREMENT, 1) FROM information_schema.COLUMNS c " +
        "JOIN information_schema.TABLES t ON t.TABLE_SCHEMA = c.TABLE_SCHEMA AND t.TABLE_NAME = c.TABLE_NAME " +
        $"WHERE c.TABLE_SCHEMA = '{_mysql.DatabaseName}' AND t.TABLE_TYPE = 'BASE TABLE' AND c.EXTRA LIKE '%auto_increment%' ORDER BY c.TABLE_NAME";

    private string StopTriggersSql =>
        $"SELECT TRIGGER_NAME FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = '{_mysql.DatabaseName}' AND LEFT(TRIGGER_NAME, {StopTriggerPrefix.Length}) = '{StopTriggerPrefix}'";
}

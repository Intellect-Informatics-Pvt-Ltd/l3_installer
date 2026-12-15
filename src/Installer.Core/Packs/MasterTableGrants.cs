using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel.Configuration;

namespace Installer.Core.Packs;

public interface IMasterTableGrants
{
    bool Enabled { get; }

    /// <summary>Makes the listed master tables read-only for the ERP's account and proves it from the grants. Returns how many.</summary>
    Task<int> ApplyAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// G55: a row written on the node into a table the state owns is lost or collides when the
/// society comes back. The account keeps reading everything; it loses INSERT, UPDATE and DELETE on
/// the masters in <c>config/node-readonly-masters.json</c>.
///
/// That list is generated in the workspace (build/generate-node-readonly-masters.py) from the
/// services' own SQL and holds only masters NO service writes. A master a service does write is not
/// on it: taking the right away would break the screen on the node and teach nobody why.
///
/// MySQL cannot subtract a table from a database-wide grant, so the database-wide write grant is
/// replaced by one grant per writable table. Stored routines run with their definer's rights and
/// are not affected.
/// </summary>
public sealed class MasterTableGrants : IMasterTableGrants
{
    public const string ListFile = "node-readonly-masters.json";

    private readonly IMySqlAccess _mysql;
    private readonly IOptions<OfflineNodeOptions> _options;
    private readonly IOptions<InstallerOptions> _installer;
    private readonly IOptions<ServicesOptions> _services;
    private readonly ILogger<MasterTableGrants> _logger;

    public MasterTableGrants(
        IMySqlAccess mysql, IOptions<OfflineNodeOptions> options, IOptions<InstallerOptions> installer,
        IOptions<ServicesOptions> services, ILogger<MasterTableGrants> logger)
    {
        _mysql = mysql;
        _options = options;
        _installer = installer;
        _services = services;
        _logger = logger;
    }

    public bool Enabled => _options.Value.MastersReadOnly;

    public async Task<int> ApplyAsync(CancellationToken cancellationToken = default)
    {
        if (!Enabled)
        {
            return 0;
        }

        var path = Path.Combine(_installer.Value.DataRoot, "config", ListFile);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"OfflineNode:MastersReadOnly is on but {ListFile} is not on this node. It travels on the medium under config/ and is copied at install.", path);
        }

        var list = JsonSerializer.Deserialize<ReadOnlyMasters>(await File.ReadAllTextAsync(path, cancellationToken));
        var readOnly = (list?.Tables ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (readOnly.Count == 0)
        {
            throw new InvalidDataException($"{path} lists no table; refusing to rewrite the account's grants from an empty list.");
        }

        var db = _mysql.DatabaseName;
        var account = $"'{_services.Value.MySql.ApplicationUser}'@'localhost'";
        var tables = (await _mysql.QueryAsync(
            $"SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA = '{db}' AND TABLE_TYPE IN ('BASE TABLE','VIEW')", cancellationToken)).Select(r => r[0]!).ToList();
        var writable = tables.Where(t => !readOnly.Contains(t)).ToList();

        // Per-table rights first, then the database-wide one goes: at no point can the ERP not write.
        foreach (var batch in writable.Chunk(100))
        {
            await _mysql.ExecuteAsync(string.Join(";\n", batch.Select(t => $"GRANT INSERT, UPDATE, DELETE ON `{db}`.`{t}` TO {account}")), cancellationToken);
        }

        var held = await WritableAsync(db, cancellationToken);
        foreach (var batch in held.Where(readOnly.Contains).Chunk(100))
        {
            await _mysql.ExecuteAsync(string.Join(";\n", batch.Select(t => $"REVOKE INSERT, UPDATE, DELETE ON `{db}`.`{t}` FROM {account}")), cancellationToken);
        }

        if (await HasDatabaseWriteAsync(db, cancellationToken))
        {
            await _mysql.ExecuteAsync($"REVOKE INSERT, UPDATE, DELETE ON `{db}`.* FROM {account}", cancellationToken);
        }

        // Read back from the server's own grant tables; the statements above are not the evidence.
        var now = await WritableAsync(db, cancellationToken);
        var missing = writable.Where(t => !now.Contains(t)).ToList();
        var left = tables.Count(readOnly.Contains);
        if (missing.Count > 0 || now.Overlaps(readOnly) || await HasDatabaseWriteAsync(db, cancellationToken))
        {
            throw new InvalidOperationException(
                $"The application account's grants are not what was asked: {missing.Count} table(s) it must write are refused ({string.Join(", ", missing.Take(3))}), or a read-only master is still writable.");
        }

        LogEvents.MastersReadOnly(_logger, left);
        return left;
    }

    private async Task<HashSet<string>> WritableAsync(string db, CancellationToken ct) =>
        (await _mysql.QueryAsync(
            $"SELECT Table_name FROM mysql.tables_priv WHERE Db = '{db}' AND User = '{_services.Value.MySql.ApplicationUser}' AND Host = 'localhost' " +
            "AND FIND_IN_SET('Insert', Table_priv) > 0 AND FIND_IN_SET('Update', Table_priv) > 0 AND FIND_IN_SET('Delete', Table_priv) > 0", ct))
        .Select(r => r[0]!).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> HasDatabaseWriteAsync(string db, CancellationToken ct) =>
        (await _mysql.QueryAsync(
            $"SELECT 1 FROM mysql.db WHERE Db IN ('{db}', '{db.Replace("_", "\\\\_", StringComparison.Ordinal)}') AND User = '{_services.Value.MySql.ApplicationUser}' AND Host = 'localhost' " +
            "AND (Insert_priv = 'Y' OR Update_priv = 'Y' OR Delete_priv = 'Y')", ct)).Count > 0;

    private sealed record ReadOnlyMasters
    {
        [JsonPropertyName("read_only")]
        public List<string> Tables { get; init; } = [];
    }
}

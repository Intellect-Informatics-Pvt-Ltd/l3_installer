using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel.Configuration;
using SharedKernel.Packs;

namespace Installer.Core.Packs;

/// <summary>What <c>checks/controls.json</c> holds: the output of <c>society_controls.sql</c> and the values it ran with, so the state runs the same question.</summary>
public sealed record SocietyControls
{
    public required string PacsId { get; init; }
    public required string From { get; init; }
    public required string To { get; init; }

    /// <summary>Section (C1..C4) → SHA-256. Equal digest, equal section.</summary>
    public required IReadOnlyDictionary<string, string> Digests { get; init; }
    public required IReadOnlyList<string> Lines { get; init; }
}

/// <summary>What <c>checks/invariants.json</c> holds: each invariant with rows against it, and the whole report.</summary>
public sealed record SocietyInvariants
{
    public required string PacsId { get; init; }
    public required IReadOnlyDictionary<string, long> Findings { get; init; }
    public required IReadOnlyList<string> Lines { get; init; }
}

/// <summary>One column as the node has it: <c>checks/columns.json</c>, per table, in order. Generated columns are left out; nobody can write them.</summary>
public sealed record PackColumn(string Name, string Type);

public interface IPackEvidence
{
    bool Enabled { get; }
    int Attempts { get; }
    Task<SocietyControls> ControlsAsync(string pacsId, DateOnly today, CancellationToken cancellationToken = default);
    Task<SocietyInvariants> InvariantsAsync(string pacsId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The two read-only SQL files of the workspace, run on the node at cut time (G43, G53). They are
/// the SAME files the state runs after it takes the pack in; a difference is then data, never method.
/// Both travel on the medium and sit in <c>&lt;DataRoot&gt;/config</c>.
/// </summary>
public sealed class PackEvidence : IPackEvidence
{
    public const string ControlsSql = "society_controls.sql";
    public const string InvariantsSql = "accounting_invariants.sql";
    public const string ControlsFile = "controls.json";
    public const string InvariantsFile = "invariants.json";
    public const string ColumnsFile = "columns.json";

    private readonly IMySqlAccess _mysql;
    private readonly IOptions<OfflineNodeOptions> _options;
    private readonly IOptions<InstallerOptions> _installer;
    private readonly ILogger<PackEvidence> _logger;

    public PackEvidence(IMySqlAccess mysql, IOptions<OfflineNodeOptions> options, IOptions<InstallerOptions> installer, ILogger<PackEvidence> logger)
    {
        _mysql = mysql;
        _options = options;
        _installer = installer;
        _logger = logger;
    }

    public bool Enabled => _options.Value.PackEvidence;
    public int Attempts => Math.Max(1, _options.Value.PackEvidenceAttempts);

    /// <summary>From 1 April of the previous financial year: the open year, and the closed one a late correction would touch (R-12).</summary>
    public static DateOnly ControlsFrom(DateOnly today) => new(today.Month >= 4 ? today.Year - 1 : today.Year - 2, 4, 1);

    public async Task<SocietyControls> ControlsAsync(string pacsId, DateOnly today, CancellationToken cancellationToken = default)
    {
        var from = ControlsFrom(today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var lines = Lines(await _mysql.RunScriptAsync(Script(ControlsSql), $"SET @pacsid={Literal(pacsId)}, @from='{from}', @to='{to}';", cancellationToken));
        var digests = lines.Select(l => l.Split('\t')).Where(c => c.Length == 4 && c[0] == "C9").ToDictionary(c => c[1], c => c[3], StringComparer.Ordinal);
        return digests.Count == 4
            ? new SocietyControls { PacsId = pacsId, From = from, To = to, Digests = digests, Lines = lines }
            : throw new InvalidOperationException($"{ControlsSql} printed {digests.Count} section digest(s) instead of 4; the pack cannot prove the books and is not written.");
    }

    public async Task<SocietyInvariants> InvariantsAsync(string pacsId, CancellationToken cancellationToken = default)
    {
        var lines = Lines(await _mysql.RunScriptAsync(Script(InvariantsSql), $"SET @pacsid={Literal(pacsId)};", cancellationToken));
        var findings = new SortedDictionary<string, long>(StringComparer.Ordinal);
        foreach (var cells in lines.Select(l => l.Split('\t')))
        {
            // "<n>-NAME <tab> violations"; the detail rows beneath carry -DETAIL names or no name at all.
            if (cells.Length >= 2 && char.IsAsciiDigit(cells[0][0]) && cells[0].Contains('-', StringComparison.Ordinal)
                && !cells[0].EndsWith("-DETAIL", StringComparison.Ordinal)
                && long.TryParse(cells[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
            {
                findings.TryAdd(cells[0], n);
            }
        }

        if (!lines.Any(l => l.StartsWith("=== END", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"{InvariantsSql} stopped before its end; a partial check reads like a clean one, so the pack is not written.");
        }

        if (findings.Count > 0)
        {
            var summary = string.Join(", ", findings.Select(f => $"{f.Key}={f.Value}"));
            LogEvents.InvariantFindings(_logger, summary);
        }

        return new SocietyInvariants { PacsId = pacsId, Findings = findings, Lines = lines };
    }

    internal static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private string Script(string name)
    {
        var path = Path.Combine(_installer.Value.DataRoot, "config", name);
        return File.Exists(path) ? path : throw new FileNotFoundException(
            $"OfflineNode:PackEvidence is on but {name} is not on this node. It travels on the medium under config/ and is copied at install.", path);
    }

    private static List<string> Lines(string output) =>
        [.. output.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)];

    private static string Literal(string value) => "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";
}

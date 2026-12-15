using System.Text.Json;
using Installer.Core.Pipeline;
using Microsoft.Extensions.Options;
using SharedKernel.Configuration;
using SharedKernel.Security;

namespace Installer.Core.Packs;

public interface IOfflineNodeSetup
{
    /// <summary>Before the site data: what the sync agent needs to know about this node, and the files the switches use.</summary>
    Task<IReadOnlyList<string>> PrepareAsync(VerifiedMedia media, CancellationToken cancellationToken = default);

    /// <summary>After the site data: the grants, which need every table to exist.</summary>
    Task<IReadOnlyList<string>> FinishAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Carries the installer's own settings to the sync agent, and the offline-node files from the
/// medium to the node.
///
/// WHY node.json EXISTS. The sync agent resolves the same options as the installer but is started
/// by the service manager, with neither the installer's appsettings nor its EPACS_ variables. On
/// Linux it therefore looked for its data under the Windows default and stopped with exit 4 on
/// every node. The service map now names the data root; everything else is here. No secret is
/// written: passwords stay in the secret store and in the variables the options name.
/// </summary>
public sealed class OfflineNodeSetup : IOfflineNodeSetup
{
    public const string FileName = "node.json";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IOptions<InstallerOptions> _installer;
    private readonly IOptions<ServicesOptions> _services;
    private readonly IOptions<PacksOptions> _packs;
    private readonly IOptions<OfflineNodeOptions> _offline;
    private readonly ISecretStore _secrets;
    private readonly IMasterTableGrants _grants;

    public OfflineNodeSetup(
        IOptions<InstallerOptions> installer, IOptions<ServicesOptions> services, IOptions<PacksOptions> packs,
        IOptions<OfflineNodeOptions> offline, IMasterTableGrants grants, ISecretStore secrets)
    {
        _secrets = secrets;
        _installer = installer;
        _services = services;
        _packs = packs;
        _offline = offline;
        _grants = grants;
    }

    public static string PathFor(string dataRoot) => Path.Combine(dataRoot, "config", FileName);

    public async Task<IReadOnlyList<string>> PrepareAsync(VerifiedMedia media, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(media);
        var i = _installer.Value;
        var config = Path.Combine(i.DataRoot, "config");
        Directory.CreateDirectory(config);
        var steps = new List<string>();

        var needed = new List<string>();
        if (_offline.Value.PackEvidence)
        {
            needed.AddRange([PackEvidence.ControlsSql, PackEvidence.InvariantsSql]);
        }

        if (_offline.Value.MastersReadOnly)
        {
            needed.Add(MasterTableGrants.ListFile);
        }

        foreach (var name in needed)
        {
            var source = media.TryResolve(VerifiedMedia.ConfigPayload, name)
                         ?? throw new VerifiedMediaException($"An OfflineNode switch is on but the medium carries no config/{name}. Build the medium from r2-stable-offline.");
            File.Copy(source, Path.Combine(config, name), overwrite: true);
        }

        var packs = JsonSerializer.Deserialize<PacksOptions>(JsonSerializer.Serialize(_packs.Value))!;
        if (!string.IsNullOrWhiteSpace(packs.SigningPfxPath))
        {
            var (key, thumbprint) = await SiteKey.KeepAsync(i.DataRoot, packs, _secrets, cancellationToken);
            packs.SigningPfxPath = key;
            steps.Add($"Site key {thumbprint} opens and is kept on the node; the state must have this thumbprint on record (ops/l2r2 offline mark --site-key).");
        }

        var node = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["//"] = "Written by the installer: the settings it installed this node with, read by the sync agent. Change a switch here and restart the agent.",
            [InstallerOptions.SectionName] = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["DataRoot"] = i.DataRoot, ["BinaryRoot"] = i.BinaryRoot, ["TempRoot"] = i.TempRoot,
                ["ExpectedSigningThumbprint"] = i.ExpectedSigningThumbprint
            },
            [ServicesOptions.SectionName] = new
            {
                MySql = new { _services.Value.MySql.Port, _services.Value.MySql.DatabaseName, _services.Value.MySql.ApplicationUser },
                Sync = new { _services.Value.Sync.HealthPort }
            },
            [PacksOptions.SectionName] = packs,
            [OfflineNodeOptions.SectionName] = _offline.Value
        };
        await File.WriteAllTextAsync(PathFor(i.DataRoot), JsonSerializer.Serialize(node, Json), cancellationToken);

        var on = new[] { (_offline.Value.IdBlocks, "IdBlocks"), (_offline.Value.PackEvidence, "PackEvidence"), (_offline.Value.MastersReadOnly, "MastersReadOnly") }
            .Where(s => s.Item1).Select(s => s.Item2).ToList();
        steps.Add($"Wrote {FileName} for the sync agent; offline-node switches on: {(on.Count == 0 ? "none" : string.Join(", ", on))}.");
        return steps;
    }

    public async Task<IReadOnlyList<string>> FinishAsync(CancellationToken cancellationToken = default)
    {
        var count = await _grants.ApplyAsync(cancellationToken);
        return count == 0 ? [] : [$"{count} state-owned master table(s) are read-only for the application account."];
    }
}

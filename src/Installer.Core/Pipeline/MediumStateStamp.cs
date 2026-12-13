using System.Text.Json;

namespace Installer.Core.Pipeline;

/// <summary>
/// The state a medium was staged for: <c>config/medium-state.json</c>, written by the workspace's
/// <c>build/stage-l2r2-medium.py --state &lt;ST&gt;</c> and hashed by the manifest like every other
/// control file (G35).
///
/// WHY. One codebase serves 21 states; a state build is r2-dev-stable code plus that state's
/// <c>appsettings.&lt;ST&gt;.json</c>, selected at run time by ASPNETCORE_ENVIRONMENT, which the
/// service map sets from the site pack's <c>state_code</c>. A Gujarat site pack on an Andhra
/// Pradesh medium therefore starts every service as "GJ", finds no <c>appsettings.GJ.json</c>,
/// and runs on the base file without a word - while the AP overlays sit unused beside it. ASP.NET
/// never fails on a missing environment file, so the installer has to.
///
/// A medium without the stamp is a state-neutral medium (the only kind before 13 Dec 2026) and
/// installs exactly as it did; the run says so.
/// </summary>
public static class MediumStateStamp
{
    public const string FileName = "medium-state.json";

    /// <summary>The stamped state code, or an exception naming what is wrong with the file.</summary>
    public static async Task<string> ReadStateAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var stream = File.OpenRead(path);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("state", out var state)
            || state.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(state.GetString()))
        {
            throw new InvalidDataException(
                $"{path} carries no `state`. It is not a stamp build/stage-l2r2-medium.py writes; the medium cannot say which state it is for.");
        }

        return state.GetString()!.Trim();
    }
}

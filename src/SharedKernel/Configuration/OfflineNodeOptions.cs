namespace SharedKernel.Configuration;

/// <summary>
/// The offline-node safeguards decided on 15 Dec 2026 (D-OFF-1, D-OFF-4, G43, G53, G55, G56).
/// Binds to the <c>OfflineNode</c> section. EVERY SWITCH IS OFF BY DEFAULT, and off means the
/// installer and the sync agent behave exactly as they did before this section existed. The
/// work lives on <c>r2-stable-offline</c> until it has been tested; the switches are what make
/// merging it a separate decision from using it.
/// </summary>
public sealed class OfflineNodeOptions
{
    public const string SectionName = "OfflineNode";

    /// <summary>
    /// The node numbers its new rows inside the id blocks the state reserved for it (carried in the
    /// site data pack's signed manifest). On: every counter is moved into its block at install and
    /// checked on every sweep; at <see cref="IdBlockWarnPercent"/> the next ledger pack asks for a
    /// further block; at <see cref="IdBlockStopPercent"/> new rows for that table are refused by
    /// name. Off: the node numbers from its highest row, as before - and a site data pack that
    /// carries blocks is refused, because ignoring them is what overwrites another society's rows.
    /// </summary>
    public bool IdBlocks { get; set; }

    /// <summary>
    /// Each ledger pack proves the books and not only the rows: every society table is accounted for
    /// (empty ones by name), the classification's hash, the control totals and the accounting
    /// invariants as files covered by the signature, and a cut that is repeated when the books moved
    /// while it ran. Off: packs are written exactly as before.
    /// </summary>
    public bool PackEvidence { get; set; }

    /// <summary>
    /// The ERP's database account cannot insert, update or delete in the state-owned master tables
    /// that no service writes (the list travels on the medium). Off: it can write everything, as before.
    /// </summary>
    public bool MastersReadOnly { get; set; }

    /// <summary>How many times one export may cut the pack when postings keep arriving during the cut.</summary>
    public int PackEvidenceAttempts { get; set; } = 3;

    public int IdBlockWarnPercent { get; set; } = 80;

    public int IdBlockStopPercent { get; set; } = 95;
}

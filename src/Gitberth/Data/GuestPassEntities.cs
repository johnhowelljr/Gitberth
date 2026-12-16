namespace Gitberth.Data;

/// <summary>
/// A guest pass: remote access to Gitberth's UI for someone with its key, at its own random address under the sites'
/// domain (https://3fa94c21.example.net), which the tunnel sends to Gitberth while the pass is alive. The key (256 hex
/// characters) is shown once when it's made; Gitberth keeps only its SHA-256.
/// </summary>
public class GuestPass
{
    public int Id { get; set; }

    /// <summary>The address's name: 8 random hex digits (3fa94c21), under <see cref="Domain"/>.</summary>
    public string Label { get; set; } = "";

    /// <summary>The sites' domain the address is under (example.net).</summary>
    public string Domain { get; set; } = "";

    /// <summary>The SHA-256 of the key, as lowercase hex. The key itself is kept nowhere.</summary>
    public string KeyHash { get; set; } = "";

    /// <summary>The key's last 4 characters, to tell passes apart.</summary>
    public string KeyEnd { get; set; } = "";

    /// <summary>The key signs a guest in once; otherwise as often as it's given, while the pass is alive.</summary>
    public bool OneTime { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When the address closes and the pass ends; null: it stays open until it's revoked.</summary>
    public DateTime? ClosesAt { get; set; }

    /// <summary>How many times the key signed a guest in, and when it last did.</summary>
    public int SignIns { get; set; }

    public DateTime? LastSignInAt { get; set; }

    /// <summary>Wrong keys given at its address: the third ends the pass.</summary>
    public int WrongKeys { get; set; }

    /// <summary>When the pass ended (revoked, three wrong keys, or its time was up); null while it's alive.</summary>
    public DateTime? EndedAt { get; set; }

    /// <summary>Why it ended: "revoked", "three wrong keys", "its time was up".</summary>
    public string? EndReason { get; set; }

    /// <summary>Who made it.</summary>
    public string? CreatedBy { get; set; }
}

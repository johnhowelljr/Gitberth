using System.Runtime.CompilerServices;
using System.Text;

namespace Gitberth.Agent;

/// <summary>
/// The container's key: every call to the agent's API carries it (Authorization: Bearer &lt;key&gt;), compared in constant
/// time. It comes in GITBERTH_AGENT_KEY, which the agent then wipes from its own environment block (what
/// /proc/1/environ shows), and which no other process gets. It's never written anywhere.
/// </summary>
internal sealed class AgentKey
{
    public const string Variable = "GITBERTH_AGENT_KEY";

    private readonly byte[] _key;

    public AgentKey(string key) => _key = Encoding.UTF8.GetBytes(key);

    /// <summary>
    /// The key from the environment, its value then wiped in place in the process's own environment block (so
    /// /proc/self/environ shows the name and nothing after it); null when there's none, or it's empty.
    /// </summary>
    public static unsafe AgentKey? TakeFromEnvironment()
    {
        var name = Libc.Utf8(Variable);
        try
        {
            var value = Libc.GetEnv(name);
            if (value is null) return null;
            var length = 0;
            while (value[length] != 0) length++;
            if (length == 0) return null;
            var key = Encoding.UTF8.GetString(value, length);
            new Span<byte>(value, length).Clear();
            return new AgentKey(key);
        }
        finally
        {
            System.Runtime.InteropServices.NativeMemory.Free(name);
        }
    }

    /// <summary>Whether an Authorization header carries the key: "Bearer &lt;key&gt;" (the scheme in any case).</summary>
    public bool Accepts(string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        return Same(Encoding.UTF8.GetBytes(authorization[7..].Trim()), _key);
    }

    /// <summary>
    /// Whether <paramref name="given"/> is <paramref name="key"/>, in time that depends only on the key's length: every byte
    /// is looked at whatever the first difference, and a shorter or longer guess is compared all the same.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.NoOptimization)]
    internal static bool Same(ReadOnlySpan<byte> given, ReadOnlySpan<byte> key)
    {
        var difference = given.Length ^ key.Length;
        for (var i = 0; i < key.Length; i++)
            difference |= key[i] ^ (i < given.Length ? given[i] : 0);
        return difference == 0 && key.Length > 0;
    }
}

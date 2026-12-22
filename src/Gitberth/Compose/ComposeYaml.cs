using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Gitberth.Compose;

/// <summary>
/// Loads the YAML of a Compose file from outside (a paste, an upload, a repo, a fork's pull request) within limits, for
/// <see cref="ComposeFiles"/> and <see cref="Sources.ComposeParser"/>. YamlDotNet builds a file's tree recursively,
/// hashing each key whole, and both readers follow its aliases and merge keys (&lt;&lt;: *anchor) recursively, so a file
/// nested thousands deep, an anchor that leads back to itself (<c>web: &amp;web {&lt;&lt;: *web}</c>, two anchors that
/// merge each other, a list that holds itself), a key that's a list or a mapping (<c>? &amp;k [*k]</c>) or aliases
/// repeated beyond reason would overflow the stack, which ends Gitberth's whole process, or keep it busy for ever. Such a
/// file is refused with a <see cref="YamlException"/> that says why and where, as YAML that can't be read is.
/// </summary>
internal static class ComposeYaml
{
    /// <summary>How deep a file may nest, its aliases followed: Compose files nest about 6 levels.</summary>
    internal const int MaxDepth = 100;

    /// <summary>How many values its aliases may add once each is written out in full.</summary>
    internal const int MaxRepeated = 100_000;

    /// <summary>The file's documents, as <see cref="YamlStream.Load(TextReader)"/> reads them.</summary>
    /// <exception cref="YamlException">It can't be read, or it's past the limits above: the message says why.</exception>
    internal static YamlStream Load(string yaml)
    {
        // Its events first, which take no stack: a file nested too deep is refused before its tree is built, and so is a key
        // that isn't plain text. YamlDotNet hashes each key whole as it builds the tree, its aliases followed: a list key
        // that holds itself would overflow the stack there, and keys that double would keep it busy for ever.
        var parser = new Parser(new StringReader(yaml));
        // One for each mapping and list open, the innermost on top: a mapping's says whether its next node is a key; a
        // list's is null.
        var open = new Stack<bool?>();
        while (parser.MoveNext())
        {
            var e = parser.Current!;
            if (open.TryPeek(out var keyNext) && keyNext == true && e is MappingStart or SequenceStart or AnchorAlias)
                throw new YamlException(e.Start, e.End, "a key is a list, a mapping or an alias (*), which a Compose file never has.");
            if (e is MappingStart or SequenceStart)
            {
                open.Push(e is MappingStart ? true : null);
                if (open.Count > MaxDepth) throw new YamlException(e.Start, e.End, $"it nests deeper than {MaxDepth} levels, which Gitberth doesn't read.");
                continue;
            }
            if (e is MappingEnd or SequenceEnd) open.Pop();
            else if (e is not (Scalar or AnchorAlias)) continue;
            // A node done: in a mapping, a key's value comes next, and after a value the next key.
            if (open.TryPop(out var parent)) open.Push(!parent);
        }
        // YamlDotNet's own limit counts every node, a scalar too, so the deepest one this file may have (inside MaxDepth
        // mappings and lists) is one deeper: Gitberth's check above has refused anything past that already, saying why.
        var stream = new YamlStream { MaxDepth = MaxDepth + 1 };
        stream.Load(new StringReader(yaml));
        if (stream.Documents.Count > 0) Check(stream.Documents[0].RootNode);
        return stream;
    }

    // The document as the readers walk it: each mapping's values (a merge key's among them) and each list's items, its
    // aliases followed (an alias is its anchor's node again), keys never. Each mapping and list is walked once: met again
    // while it's still being walked, it leads back to itself; met again after, its size and height are known.
    private static void Check(YamlNode root)
    {
        var walked = new Dictionary<YamlNode, (long Size, int Height)>(ReferenceEqualityComparer.Instance);
        var open = new HashSet<YamlNode>(ReferenceEqualityComparer.Instance);
        var scalars = 0L;

        // depth: the mappings and lists that hold the node, itself among them. Size: its values once its aliases are
        // written out; height: how many mappings and lists deep it goes.
        (long Size, int Height) Walk(YamlNode node, int depth)
        {
            IEnumerable<YamlNode> children;
            if (node is YamlMappingNode mapping) children = mapping.Children.Values;
            else if (node is YamlSequenceNode list) children = list.Children;
            else
            {
                scalars++;
                return (1, 0);
            }
            if (walked.TryGetValue(node, out var known))
                return depth + known.Height - 1 > MaxDepth ? throw TooDeep(node) : known;
            if (!open.Add(node))
                throw new YamlException(node.Start, node.End, $"{(node.Anchor.IsEmpty ? "a value" : "&" + node.Anchor.Value)} leads back to itself (through << or *), so it would never end.");
            if (depth > MaxDepth) throw TooDeep(node);
            var (size, height) = (1L, 1);
            foreach (var child in children)
            {
                var below = Walk(child, depth + 1);
                (size, height) = (Math.Min(size + below.Size, long.MaxValue / 2), Math.Max(height, below.Height + 1));
            }
            open.Remove(node);
            walked[node] = (size, height);
            return (size, height);
        }

        // Without aliases a file's values are its nodes, each once: only what its aliases repeat counts.
        if (Walk(root, 1).Size - walked.Count - scalars > MaxRepeated)
            throw new YamlException(root.Start, root.End,
                $"its aliases (*) would add more than {MaxRepeated.ToString("N0", CultureInfo.InvariantCulture)} values once written out, which Gitberth doesn't read.");
    }

    private static YamlException TooDeep(YamlNode node) =>
        new(node.Start, node.End, $"with its aliases followed, it nests deeper than {MaxDepth} levels, which Gitberth doesn't read.");
}

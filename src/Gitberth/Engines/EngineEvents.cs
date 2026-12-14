namespace Gitberth.Engines;

/// <summary>
/// An engine's events by Docker's names, which Gitberth reads them by. Podman's Docker-compatible stream says most of them
/// as Docker does (its "died" comes as die), but a removal is "remove" where Docker says "destroy" (a container, a volume)
/// or "delete" (an image); and a volume's event leaves its Actor.ID empty, with the name as an attribute.
/// </summary>
public static class EngineEvents
{
    /// <summary>
    /// An event's action by Docker's name: a container's or a volume's remove is destroy, an image's is delete; anything else
    /// stays (a network's remove is one of Docker's own, a swarm's). Podman's event filters go by its own names, so a filter
    /// of actions asks for "remove" too.
    /// </summary>
    public static string DockerAction(string type, string action) => action == "remove"
        ? type switch
        {
            "container" or "volume" => "destroy",
            "image" => "delete",
            _ => action,
        }
        : action;

    /// <summary>
    /// A network's event in Docker's shape, which Gitberth reads them in: the network's ID as the actor, its name as the
    /// "name" attribute, a join's or a leave's container as the "container" attribute, and a removal as destroy. Podman's say
    /// the network by its name only (a "network" attribute, with "name" left empty), call a removal "remove", and give a
    /// join's or a leave's container as the actor (its name as "name"): its name stands for the network's ID there. Docker's
    /// events (no "network" attribute) come back as they are.
    /// </summary>
    public static (string Action, string Id, Dictionary<string, string> Attributes) DockerNetworkEvent(string action, string id, Dictionary<string, string> attributes)
    {
        if (!attributes.TryGetValue("network", out var network) || network.Length == 0) return (action, id, attributes);
        var shaped = new Dictionary<string, string>(attributes, StringComparer.Ordinal) { ["name"] = network };
        shaped.Remove("network");
        if (action is "connect" or "disconnect")
        {
            shaped["container"] = id;
            id = network;
        }
        return (action == "remove" ? "destroy" : action, id, shaped);
    }
}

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
}

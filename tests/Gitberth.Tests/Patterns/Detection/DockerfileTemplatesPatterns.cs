namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/Detection/DockerfileTemplates.Functions.cs: a Python requirement, as pyproject.toml's dependencies give them.</summary>
public sealed class DockerfileTemplatesPatterns : IPatternTable
{
    private const string Type = "Gitberth.Detection.DockerfileTemplates";

    public static IEnumerable<PatternCase> Cases =>
    [
        // PEP 508 as one line of a requirements file: a name, its extras, versions (in ( ) or not) or a URL, then markers.
        PatternCase.For(Type, "Requirement", "3194f69a")
            .Matches("httpx")
            .Matches("a")
            .Matches("fastapi>=0.115")
            .Matches("fastapi[standard]>=0.115,<1 ; python_version >= '3.10'")
            .Matches("requests [security, tests] >= 2.8.1, == 2.8.*")
            .Matches("requests (>=2.8.1)")
            .Matches("torch==2.1.0+cpu")
            .Matches("foo===1.0-weird")
            .Matches("Django~=4.2")
            .Matches("pip @ https://github.com/pypa/pip/archive/1.3.1.zip#sha1=da9234ee")
            .Matches("name[]")
            .Matches("x;sys_platform=='win32'")
            .Rejects("")
            .Rejects("-r other.txt")
            .Rejects("--index-url http://127.0.0.1:2375/")
            .Rejects("ADD http://127.0.0.1:2375/containers/json /x")
            .Rejects("COPY <<'GITBERTH_EOF' /tmp/rest")
            .Rejects("httpx\n")
            .Rejects("_private")
            .Rejects("name-")
            .Rejects("requests[security")
            .Rejects("requests >=")
            .Rejects("requests >= 2.0,")
            .Rejects("git+https://github.com/x/y.git")
            .Rejects("pkg @"),
    ];
}

using Gitberth.Diagnosis;

namespace Gitberth.Tests.Diagnosis;

/// <summary>Where in a container a volume belongs.</summary>
public sealed class FoldersTests
{
    [Theory]
    [InlineData("/data", true)]
    [InlineData("/data/files", true)]
    [InlineData("/config", true)]
    [InlineData("/app/data", true)]
    [InlineData("/app/uploads", true)]
    [InlineData("/var/lib/shop", true)]
    [InlineData("/usr/share/shop", true)]
    [InlineData("/home/node/data", true)]
    // The code's own folders, and what its build fills.
    [InlineData("/app", false)]
    [InlineData("/app/wwwroot", false)]
    [InlineData("/usr/src/app/dist", false)]
    [InlineData("/home/node", false)]
    [InlineData("/", false)]
    // The system's.
    [InlineData("/etc/shop", false)]
    [InlineData("/var/log", false)]
    [InlineData("/tmp/x", false)]
    [InlineData("data", false)]
    public void A_volume_goes_where_data_is_and_never_over_the_code(string folder, bool can) => Assert.Equal(can, Folders.CanBeVolume(folder));

    [Theory]
    [InlineData("/data/files", "/data/mail", "/data")]
    [InlineData("/data", "/data/files", "/data")]
    [InlineData("/data/", "/data", "/data")]
    [InlineData("/data", "/uploads", "/data /uploads")]
    // Side by side in the code's folder: one volume each, never one over the code.
    [InlineData("/app/data", "/app/uploads", "/app/data /app/uploads")]
    [InlineData("/data", "/etc/x", "/data")]
    public void Folders_side_by_side_share_a_volume_when_one_can_go_above_them(string one, string other, string volumes) =>
        Assert.Equal(volumes.Split(' '), Folders.ForVolumes(one, [other]));

    [Theory]
    [InlineData("/data/shop.db", "/data")]
    [InlineData("/data/files", "/data/files")]
    [InlineData("/data/files/", "/data/files")]
    [InlineData("/data/.cache", "/data/.cache")]
    [InlineData("/shop.db", "/")]
    public void A_files_folder_is_the_one_its_in(string path, string folder) => Assert.Equal(folder, Folders.Of(path));

    [Theory]
    [InlineData("/data", "data")]
    [InlineData("/var/lib/My Shop", "my-shop")]
    [InlineData("/ü", "data")]
    [InlineData("/taken", "taken-2")]
    public void A_volume_is_named_after_its_folder(string folder, string name) => Assert.Equal(name, Folders.VolumeName(folder, ["taken"]));
}

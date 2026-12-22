namespace Gitberth.Tests.Patterns;

/// <summary>src/Gitberth/ImageResizing/ImageConfig.cs: an image optimizer's own path, which /_vercel/image never fetches.</summary>
public sealed class ImageConfigPatterns : IPatternTable
{
    private const string Type = "Gitberth.ImageResizing.ImageConfig";

    public static IEnumerable<PatternCase> Cases =>
    [
        // /_vercel/image or /_next/image, the whole path or with more after a slash, however many slashes start it and in
        // any case: never another path that only starts the same way.
        PatternCase.For(Type, "RecursivePattern", "4de460bc")
            .Matches("/_vercel/image", ("1", "vercel"))
            .Matches("/_next/image/x.jpg", ("1", "next"))
            .Matches("//_vercel/image")
            .Matches("/_VERCEL/Image")
            .Rejects("/_vercel/images")
            .Rejects("/_vercel/image.jpg")
            .Rejects("/assets/_vercel/image")
            .Rejects("_vercel/image")
            .Rejects("/_vercel/image\n")
            .Rejects("/photo.jpg"),
    ];
}

using Microsoft.Extensions.DependencyInjection;

namespace Gitberth.Tests;

/// <summary>The component tests' rig itself: every service Gitberth registers is there, built, for any page to inject.</summary>
public sealed class PageRigTests
{
    [Fact]
    public void Every_service_Gitberth_registers_is_built_for_a_page()
    {
        using var page = new PageRig();
        var types = page.Services
            .Select(d => d.ServiceType)
            .Where(t => !t.IsGenericTypeDefinition && Ours(t))
            .Distinct()
            .ToList();

        var failed = new List<string>();
        foreach (var type in types)
        {
            try
            {
                page.Services.GetRequiredService(type);
            }
            catch (Exception ex)
            {
                failed.Add($"{type}: {ex.Message}");
            }
        }

        Assert.True(types.Count > 150, $"Only {types.Count} services.");
        Assert.Empty(failed);
    }

    private static bool Ours(Type type) =>
        type.Namespace?.StartsWith("Gitberth", StringComparison.Ordinal) == true
        || (type.IsGenericType && type.GetGenericArguments().Any(Ours));
}

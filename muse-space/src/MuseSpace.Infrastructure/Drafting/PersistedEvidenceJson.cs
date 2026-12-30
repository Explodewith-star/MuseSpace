using System.Text.Json;

namespace MuseSpace.Infrastructure.Drafting;

internal static class PersistedEvidenceJson
{
    // Approved evidence must have one interpretation, including for readers that ignore case.
    internal static void RequireUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                    throw new JsonException("Repeated property in persisted evidence.");
                RequireUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                RequireUniqueProperties(item);
        }
    }
}

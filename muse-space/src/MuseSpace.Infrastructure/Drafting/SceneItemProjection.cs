namespace MuseSpace.Infrastructure.Drafting;

// A projection is a diagnostic for one caller-identified item. It cannot create
// an entity from a generated topic, grant a repair or update chapter memory.
internal enum ItemPosition { Unknown, Placed, Held, Released }
internal sealed record ItemReading(ItemPosition Position, LocatedReading? Basis, LocatedReading? Contact,
    LocatedReading? Pending);

internal static class SceneItemProjection
{
    public static ItemReading Read(SceneAnalysis scene, string item)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(item);
        var position = ItemPosition.Unknown;
        LocatedReading? basis = null, contact = null, pending = null;
        foreach (var entry in scene.Timeline)
        {
            var row = entry.Reading;
            if (row.Topic != item) continue;
            switch (row.Kind)
            {
                case EventKind.Place:
                case EventKind.Take:
                    // A topic label on its own is not evidence that an item moved.
                    // Keep a clipped reference pending until a complete anchor is available.
                    if (!row.Citation.Quote.Contains(item, StringComparison.Ordinal))
                    {
                        pending = entry;
                        break;
                    }
                    position = row.Kind == EventKind.Place ? ItemPosition.Placed : ItemPosition.Held;
                    basis = entry;
                    pending = contact = null;
                    break;
                case EventKind.Release:
                    if (basis is null || row.Actor != basis.Reading.Actor)
                    {
                        pending = entry;
                        break;
                    }
                    contact = null;
                    if (position == ItemPosition.Held)
                    {
                        position = ItemPosition.Released;
                        basis = entry;
                    }
                    break;
                case EventKind.Touch:
                    if (basis is null) pending = entry;
                    else contact = entry;
                    break;
                case EventKind.Hold:
                    // "Still holding" is a claim, not an acquisition.
                    if (position != ItemPosition.Held || basis?.Reading.Actor != row.Actor)
                        pending = entry;
                    break;
            }
        }
        return new(pending is null ? position : ItemPosition.Unknown, basis, contact, pending);
    }
}

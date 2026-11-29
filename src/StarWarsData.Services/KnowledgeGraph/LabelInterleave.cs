namespace StarWarsData.Services;

/// <summary>
/// Orders items round-robin by a key (the edge label), keeping each key's own order:
/// a1, b1, c1, a2, b2, c2, … Graph queries spend their node budget in this order, so when a
/// hub has more neighbours than the budget every requested label keeps a share instead of
/// whichever label the database happened to return first (Coruscant's 110 hosted battles
/// vanished behind 200 homeworld/headquarters edges).
/// </summary>
internal static class LabelInterleave
{
    public static List<T> RoundRobin<T>(IReadOnlyList<T> items, Func<T, string> key)
    {
        if (items.Count < 2)
            return [.. items];

        var groups = new List<Queue<T>>();
        var byKey = new Dictionary<string, Queue<T>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var k = key(item) ?? string.Empty;
            if (!byKey.TryGetValue(k, out var q))
            {
                q = new Queue<T>();
                byKey[k] = q;
                groups.Add(q);
            }
            q.Enqueue(item);
        }
        if (groups.Count == 1)
            return [.. items];

        var result = new List<T>(items.Count);
        while (result.Count < items.Count)
            foreach (var q in groups)
                if (q.TryDequeue(out var item))
                    result.Add(item);
        return result;
    }
}

namespace StarWarsData.Services;

/// <summary>
/// Parses Wookieepedia galaxy-map grid squares (e.g. "L-9") into zero-based column/row indices.
/// Columns are letters A–Z, rows are 1–20.
/// </summary>
internal static class GridSquare
{
    public static bool TryParse(string? gridSquare, out int col, out int row)
    {
        col = 0;
        row = 0;
        if (string.IsNullOrWhiteSpace(gridSquare))
            return false;
        var parts = gridSquare.Split('-', 2);
        if (parts.Length != 2)
            return false;
        var letter = parts[0].Trim().ToUpperInvariant();
        if (letter.Length != 1 || letter[0] < 'A' || letter[0] > 'Z')
            return false;
        if (!int.TryParse(parts[1].Trim(), out var num) || num < 1 || num > 20)
            return false;
        col = letter[0] - 'A';
        row = num - 1;
        return true;
    }
}

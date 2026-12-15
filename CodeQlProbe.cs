namespace Jellyfin.Plugin.TorrentThrottle;

/// <summary>Throwaway: patterns CodeQL flags at warning and note level.</summary>
internal static class CodeQlProbe
{
    /// <summary>Probe.</summary>
    /// <param name="a">First.</param>
    /// <param name="b">Second.</param>
    /// <returns>Something.</returns>
    internal static int Probe(int a, int b)
    {
        var result = a * 31;
        result = b;
        if (a > 0)
        {
            if (b > 0)
            {
                return result;
            }
        }

        return 0;
    }
}

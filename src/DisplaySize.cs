namespace NvdaAddonSync
{
    internal static class DisplaySize
    {
        public static string Format(long bytes)
        {
            const double bytesPerMb = 1000000;
            const double bytesPerGb = 1000 * bytesPerMb;
            if (bytes >= bytesPerGb)
            {
                return (bytes / bytesPerGb).ToString("0.##") + " GB";
            }
            if (bytes > 0 && bytes < 0.01 * bytesPerMb)
            {
                return "under 0.01 MB";
            }
            var mb = bytes / bytesPerMb;
            return mb.ToString(mb >= 10 ? "0.#" : "0.##") + " MB";
        }
    }
}

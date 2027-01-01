namespace Boxy.Web.Services;

public static class LocalFiles
{
    // Best-effort delete of a local scratch file (ffmpeg temp in/out).
    public static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            /* best-effort scratch cleanup */
        }
    }
}

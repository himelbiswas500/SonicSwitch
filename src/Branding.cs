using System.Reflection;

namespace SonicSwitch;

public static class Branding
{
    public const string AppName = "SonicSwitch";
    public const string Developer = "Himel Biswas";
    public const string GitHubProfile = "https://github.com/himelbiswas500";
    public const string Email = "himelbiswas500@gmail.com";

    public const string Tagline = "Smart audio device switching for Windows";
    public const string? RepoUrl = "https://github.com/himelbiswas500/SonicSwitch";

    public static string Version
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }
}

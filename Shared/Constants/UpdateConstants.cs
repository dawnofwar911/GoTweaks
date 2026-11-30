namespace Shared.Constants
{
    /// <summary>
    /// Where GoTweaks looks for updates. This fork (dawnofwar911/GoTweaks) publishes its own
    /// releases with scripts/Publish-Release.ps1; upstream (corando98) builds are signed with a
    /// different certificate and would not install over this one.
    /// </summary>
    public static class UpdateConstants
    {
        public const string RepoPath = "dawnofwar911/GoTweaks";
        public const string LatestReleaseApi = "https://api.github.com/repos/" + RepoPath + "/releases/latest";
        public const string ReleasesPage = "https://github.com/" + RepoPath + "/releases";
    }
}

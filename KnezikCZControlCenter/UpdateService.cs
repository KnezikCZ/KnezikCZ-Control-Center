using System.Net.Http;
using System.Text.Json;

namespace KnezikCZControlCenter
{
    public class UpdateService
    {
        private const string RepositoryOwner = "KnezikCZ";
        private const string RepositoryName = "KnezikCZ-Control-Center";

        private static readonly HttpClient client = new HttpClient();

        public async Task<string?> CheckForUpdateAsync(string currentVersion)
        {
            try
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "KnezikCZ-Control-Center");

                string url =
                    $"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases/latest";

                using HttpResponseMessage response =
                    await client.GetAsync(url);

                response.EnsureSuccessStatusCode();

                string json = await response.Content.ReadAsStringAsync();

                using JsonDocument document = JsonDocument.Parse(json);

                string latestVersion =
                    document.RootElement.GetProperty("tag_name").GetString() ?? "";

                latestVersion = latestVersion.TrimStart('v');

                currentVersion = currentVersion.TrimStart('v');

                if (Version.TryParse(latestVersion, out Version? latest) &&
                    Version.TryParse(currentVersion, out Version? current))
                {
                    if (latest > current)
                    {
                        return latestVersion;
                    }
                }

                return null;
            }
            catch
            {
                return null;
            }
        }
    }
}
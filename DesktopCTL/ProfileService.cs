using System.Text.Json;

namespace DesktopCTL
{
    public class ProfileService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public string GetProfileDirectory()
        {
            Directory.CreateDirectory(AppPaths.ProfilesDirectory);
            return AppPaths.ProfilesDirectory;
        }

        public bool Exists(string profileName)
        {
            var fileName = SanitizeFileName(profileName) + ".json";
            var filePath = Path.Combine(GetProfileDirectory(), fileName);
            return File.Exists(filePath);
        }

        public void Save(Profile profile)
        {
            profile.UpdatedAt = DateTime.Now;

            var fileName = SanitizeFileName(profile.ProfileName) + ".json";
            var filePath = Path.Combine(GetProfileDirectory(), fileName);
            var json = JsonSerializer.Serialize(profile, JsonOptions);

            File.WriteAllText(filePath, json);
        }

        public Profile? Load(string profileName)
        {
            var fileName = SanitizeFileName(profileName) + ".json";
            var filePath = Path.Combine(GetProfileDirectory(), fileName);

            if (!File.Exists(filePath))
                return null;

            var json = File.ReadAllText(filePath);
            return JsonSerializer.Deserialize<Profile>(json, JsonOptions);
        }

        public List<Profile> LoadAll()
        {
            var dir = GetProfileDirectory();
            var profiles = new List<Profile>();

            foreach (var filePath in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var json = File.ReadAllText(filePath);
                    var profile = JsonSerializer.Deserialize<Profile>(json, JsonOptions);
                    if (profile != null)
                        profiles.Add(profile);
                }
                catch
                {
                    // 破損したJSONファイルはスキップ
                }
            }

            return profiles;
        }

        public void Delete(string profileName)
        {
            var fileName = SanitizeFileName(profileName) + ".json";
            var filePath = Path.Combine(GetProfileDirectory(), fileName);

            if (File.Exists(filePath))
                File.Delete(filePath);
        }

        internal static string SanitizeFileName(string name)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            foreach (var c in invalidChars)
            {
                name = name.Replace(c, '_');
            }
            return name;
        }
    }

    public class LastPositionService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private string GetLastPositionDirectory()
        {
            Directory.CreateDirectory(AppPaths.LastPositionsDirectory);
            return AppPaths.LastPositionsDirectory;
        }

        public void Save(string profileName, List<LastPosition> positions)
        {
            var fileName = ProfileService.SanitizeFileName(profileName) + "_positions.json";
            var filePath = Path.Combine(GetLastPositionDirectory(), fileName);
            var json = JsonSerializer.Serialize(positions, JsonOptions);

            File.WriteAllText(filePath, json);
        }

        public List<LastPosition> Load(string profileName)
        {
            var fileName = ProfileService.SanitizeFileName(profileName) + "_positions.json";
            var filePath = Path.Combine(GetLastPositionDirectory(), fileName);

            if (!File.Exists(filePath))
                return new List<LastPosition>();

            try
            {
                var json = File.ReadAllText(filePath);
                return JsonSerializer.Deserialize<List<LastPosition>>(json, JsonOptions) ?? new List<LastPosition>();
            }
            catch
            {
                return new List<LastPosition>();
            }
        }
    }
}

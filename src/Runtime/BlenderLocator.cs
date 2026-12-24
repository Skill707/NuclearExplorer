using System.Text.RegularExpressions;
using Microsoft.Win32;
using UnityExplorer.Config;

namespace UnityExplorer.Runtime
{
    internal static class BlenderLocator
    {
        internal static string FindExecutable()
        {
            string configured = (ConfigManager.Blender_Path?.Value ?? string.Empty).Trim().Trim('"');
            if (!string.IsNullOrEmpty(configured))
            {
                configured = Environment.ExpandEnvironmentVariables(configured);
                if (!Path.IsPathRooted(configured))
                    throw new FileNotFoundException("Blender Path must be an absolute path to blender.exe or its folder: " + configured);
                string executable = Directory.Exists(configured) ? Path.Combine(configured, "blender.exe") : configured;
                if (!File.Exists(executable))
                    throw new FileNotFoundException("Blender Path does not point to an existing Blender executable: " + executable);
                return Path.GetFullPath(executable);
            }

            foreach (string candidate in Candidates())
                if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate)) return Path.GetFullPath(candidate);
            throw new FileNotFoundException("Blender was not found. Set Blender Path in UnityExplorer settings to the full path to blender.exe.");
        }

        private static IEnumerable<string> Candidates()
        {
            foreach (string location in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
            {
                string directory = Environment.ExpandEnvironmentVariables(location.Trim().Trim('"'));
                string candidate = CombineExecutable(directory);
                if (candidate != null) yield return candidate;
            }

            foreach (RegistryKey root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                string registered = RegistryValue(root, @"Software\Microsoft\Windows\CurrentVersion\App Paths\blender.exe", null);
                if (!string.IsNullOrEmpty(registered)) yield return Environment.ExpandEnvironmentVariables(registered.Trim().Trim('"'));
            }

            var roots = new[] {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
            };
            foreach (string root in roots.Where(root => !string.IsNullOrEmpty(root)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (string candidate in FoundationCandidates(Path.Combine(root, "Blender Foundation"))) yield return candidate;
                yield return Path.Combine(Path.Combine(root, "Blender"), "blender.exe");
            }

            // The game and Blender may reside in different Steam libraries.
            DirectoryInfo gameDirectory = Directory.GetParent(Application.dataPath);
            string gameCommon = gameDirectory?.Parent?.FullName;
            if (!string.IsNullOrEmpty(gameCommon)) yield return Path.Combine(Path.Combine(gameCommon, "Blender"), "blender.exe");
            foreach (string steam in SteamRoots())
                foreach (string library in SteamLibraries(steam))
                    yield return Path.Combine(Path.Combine(Path.Combine(library, "steamapps"), "common"), @"Blender\blender.exe");
        }

        private static IEnumerable<string> FoundationCandidates(string root)
        {
            yield return Path.Combine(root, "blender.exe");
            string[] directories;
            try { directories = Directory.Exists(root) ? Directory.GetDirectories(root, "Blender *") : new string[0]; }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (string directory in directories.OrderByDescending(BlenderVersion).ThenByDescending(x => x, StringComparer.OrdinalIgnoreCase))
                yield return Path.Combine(directory, "blender.exe");
        }

        private static Version BlenderVersion(string directory)
        {
            Match match = Regex.Match(Path.GetFileName(directory), @"^Blender\s+(\d+(?:\.\d+){1,3})", RegexOptions.IgnoreCase);
            if (match.Success)
                try { return new Version(match.Groups[1].Value); } catch (ArgumentException) { }
            return new Version(0, 0);
        }

        private static IEnumerable<string> SteamRoots()
        {
            string local = RegistryValue(Registry.CurrentUser, @"Software\Valve\Steam", "SteamPath");
            string machine = RegistryValue(Registry.LocalMachine, @"Software\Valve\Steam", "InstallPath");
            string x86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
            var roots = new[] { local, machine, string.IsNullOrEmpty(x86) ? null : Path.Combine(x86, "Steam") };
            return roots.Where(path => !string.IsNullOrEmpty(path)).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        private static IEnumerable<string> SteamLibraries(string steam)
        {
            yield return steam;
            string file = Path.Combine(Path.Combine(steam, "steamapps"), "libraryfolders.vdf");
            string text;
            try { text = File.Exists(file) ? File.ReadAllText(file) : string.Empty; }
            catch (IOException) { yield break; }
            catch (UnauthorizedAccessException) { yield break; }
            foreach (Match match in Regex.Matches(text, @"(?m)^\s*""path""\s*""((?:\\.|[^""\\])*)""", RegexOptions.IgnoreCase))
            {
                string path = match.Groups[1].Value.Replace(@"\\", @"\");
                if (Path.IsPathRooted(path)) yield return path;
            }
        }

        private static string CombineExecutable(string directory)
        {
            if (string.IsNullOrEmpty(directory)) return null;
            try { return Path.Combine(directory, "blender.exe"); }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static string RegistryValue(RegistryKey root, string path, string name)
        {
            try { using (RegistryKey key = root.OpenSubKey(path)) return key?.GetValue(name) as string; }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException) { return null; }
        }
    }
}

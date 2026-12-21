using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using Colossal.IO.AssetDatabase;
using Colossal.Localization;
using Colossal.PSI.Environment;
using Game.SceneFlow;

namespace CS2M.Util
{
    /// <summary>
    ///     Loads CS2M localization files from the mod's lang directory directly into
    ///     Cities: Skylines II's native LocalizationManager so no external localization mod is required.
    /// </summary>
    public static class LocaleLoader
    {
        private static string ResolveModDirectory()
        {
            if (Mod.Instance != null &&
                GameManager.instance?.modManager != null &&
                GameManager.instance.modManager.TryGetExecutableAsset(Mod.Instance, out ExecutableAsset asset) &&
                !string.IsNullOrEmpty(asset?.path))
            {
                return Path.GetDirectoryName(asset.path);
            }

            string loc = Assembly.GetExecutingAssembly().Location;
            if (!string.IsNullOrEmpty(loc))
            {
                return Path.GetDirectoryName(loc);
            }

            string fallback = Path.Combine(EnvPath.kUserDataPath, "Mods", Mod.Name);
            return Directory.Exists(fallback) ? fallback : null;
        }

        public static void LoadLocales()
        {
            try
            {
                string assemblyDir = ResolveModDirectory();
                if (string.IsNullOrEmpty(assemblyDir))
                {
                    Log.Warn("Could not resolve mod directory for native locale loading.");
                    return;
                }

                string langDir = Path.Combine(assemblyDir, "lang");
                if (!Directory.Exists(langDir))
                {
                    Log.Warn($"Locale directory not found at '{langDir}'");
                    return;
                }

                LocalizationManager manager = GameManager.instance?.localizationManager;
                if (manager == null)
                {
                    return;
                }

                Dictionary<string, string> fallback = null;
                string fallbackPath = Path.Combine(langDir, "en-US.json");
                if (File.Exists(fallbackPath))
                {
                    fallback = ParseFlatJsonObject(File.ReadAllText(fallbackPath, Encoding.UTF8));
                }

                foreach (string file in Directory.GetFiles(langDir, "*.json"))
                {
                    string localeId = Path.GetFileNameWithoutExtension(file);
                    Dictionary<string, string> entries = ParseFlatJsonObject(File.ReadAllText(file, Encoding.UTF8));

                    if (fallback != null && !string.Equals(localeId, "en-US", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (KeyValuePair<string, string> kv in fallback)
                        {
                            if (!entries.ContainsKey(kv.Key))
                            {
                                entries[kv.Key] = kv.Value;
                            }
                        }
                    }

                    manager.AddSource(localeId, new MemorySource(entries));
                    Log.Debug($"Registered locale '{localeId}' with {entries.Count} entries.");
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Failed to register native locales: {ex}");
            }
        }

        /// <summary>
        ///     Minimal, dependency-free parser for flat JSON string dictionaries ("key": "value").
        /// </summary>
        public static Dictionary<string, string> ParseFlatJsonObject(string json)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(json))
            {
                return result;
            }

            int i = 0;
            int n = json.Length;

            void SkipWs()
            {
                while (i < n && char.IsWhiteSpace(json[i])) i++;
            }

            string ReadString()
            {
                SkipWs();
                if (i >= n || json[i] != '"') return null;
                i++;
                var sb = new StringBuilder();
                while (i < n)
                {
                    char c = json[i++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\' && i < n)
                    {
                        char esc = json[i++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u' when i + 4 <= n:
                                string hex = json.Substring(i, 4);
                                i += 4;
                                if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out int code))
                                {
                                    sb.Append((char)code);
                                }
                                break;
                            default:
                                sb.Append(esc);
                                break;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }

                return sb.ToString();
            }

            SkipWs();
            if (i >= n || json[i] != '{') return result;
            i++;

            while (i < n)
            {
                SkipWs();
                if (i >= n || json[i] == '}') break;

                string key = ReadString();
                if (key == null) break;

                SkipWs();
                if (i >= n || json[i] != ':') break;
                i++;

                string val = ReadString();
                if (val == null) break;

                result[key] = val;

                SkipWs();
                if (i < n && json[i] == ',') i++;
            }

            return result;
        }
    }
}

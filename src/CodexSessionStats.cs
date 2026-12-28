using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CodexQuotaAutopilot
{
    internal static class CodexSessionStats
    {
        // 固定折算规则：每百万 Token 折合人民币 ¥13.40，美元按固定倍率 6.68 换算
        private const double CnyPerMillionTokens = 13.40;
        private const double UsdToCnyRate = 6.68;

        public static UsageStats ReadToday()
        {
            UsageStats stats = new UsageStats();
            try
            {
                string sessionsRoot = Path.Combine(AppPaths.CodexDir, "sessions");
                if (!Directory.Exists(sessionsRoot))
                {
                    stats.Ok = true;
                    return stats;
                }

                DateTime todayLocal = DateTime.Today;
                DateTime todayUtc = DateTime.UtcNow.Date;
                DateTime yesterdayUtc = todayUtc.AddDays(-1);
                List<string> dirs = new List<string>();
                AddDateDir(dirs, sessionsRoot, todayLocal);
                AddDateDir(dirs, sessionsRoot, todayUtc);
                AddDateDir(dirs, sessionsRoot, yesterdayUtc);

                HashSet<string> seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                long totalFreshInput = 0;
                long totalCachedInput = 0;
                long totalCacheWrite = 0;
                long totalOutput = 0;
                long requests = 0;

                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    string[] files;
                    try { files = Directory.GetFiles(dir, "*.jsonl"); }
                    catch { continue; }
                    foreach (string file in files)
                    {
                        if (!seenFiles.Add(file)) continue;
                        ScanFile(file, todayLocal, ref totalFreshInput, ref totalCachedInput, ref totalCacheWrite, ref totalOutput, ref requests);
                    }
                }

                stats.Requests = requests;
                stats.RealTokens = totalFreshInput + totalCachedInput + totalCacheWrite + totalOutput;
                stats.CostCny = (stats.RealTokens / 1000000.0) * CnyPerMillionTokens;
                stats.CostUsd = stats.CostCny / UsdToCnyRate;
                long cacheable = totalFreshInput + totalCachedInput + totalCacheWrite;
                stats.CacheHitRate = cacheable > 0 ? (double)totalCachedInput / (double)cacheable : 0.0;
                stats.Ok = true;
            }
            catch (Exception ex)
            {
                stats.Error = ex.Message;
            }
            return stats;
        }

        private static void AddDateDir(List<string> dirs, string root, DateTime date)
        {
            string d = Path.Combine(root, date.Year.ToString("0000"), date.Month.ToString("00"), date.Day.ToString("00"));
            if (!dirs.Contains(d)) dirs.Add(d);
        }

        private static void ScanFile(
            string path,
            DateTime todayLocal,
            ref long totalFreshInput,
            ref long totalCachedInput,
            ref long totalCacheWrite,
            ref long totalOutput,
            ref long requests)
        {
            bool hasPrev = false;
            long prevInput = 0, prevCached = 0, prevWrite = 0, prevOutput = 0;

            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                    {
                        if (line.Length == 0 || line.IndexOf("\"token_count\"", StringComparison.Ordinal) < 0) continue;

                        Dictionary<string, object> obj = JsonHelper.ParseObject(line);
                        if (obj == null) continue;
                        Dictionary<string, object> payload = JsonHelper.GetDict(obj, "payload");
                        Dictionary<string, object> info = JsonHelper.GetDict(payload, "info");
                        if (info == null) continue;

                        Dictionary<string, object> totalUsage = JsonHelper.GetDict(info, "total_token_usage");
                        Dictionary<string, object> lastUsage = JsonHelper.GetDict(info, "last_token_usage");

                        long dInput = 0, dCached = 0, dWrite = 0, dOutput = 0;
                        if (totalUsage != null)
                        {
                            long cIn = JsonHelper.GetLong(totalUsage, "input_tokens");
                            long cCa = JsonHelper.GetLong(totalUsage, "cached_input_tokens");
                            long cWr = JsonHelper.GetLong(totalUsage, "cache_write_input_tokens");
                            long cOu = JsonHelper.GetLong(totalUsage, "output_tokens");

                            if (!hasPrev)
                            {
                                hasPrev = true;
                                dInput = cIn;
                                dCached = cCa;
                                dWrite = cWr;
                                dOutput = cOu;
                            }
                            else if (cIn >= prevInput && cCa >= prevCached && cWr >= prevWrite && cOu >= prevOutput)
                            {
                                dInput = cIn - prevInput;
                                dCached = cCa - prevCached;
                                dWrite = cWr - prevWrite;
                                dOutput = cOu - prevOutput;
                            }
                            else if (lastUsage != null)
                            {
                                dInput = JsonHelper.GetLong(lastUsage, "input_tokens");
                                dCached = JsonHelper.GetLong(lastUsage, "cached_input_tokens");
                                dWrite = JsonHelper.GetLong(lastUsage, "cache_write_input_tokens");
                                dOutput = JsonHelper.GetLong(lastUsage, "output_tokens");
                            }
                            prevInput = cIn;
                            prevCached = cCa;
                            prevWrite = cWr;
                            prevOutput = cOu;
                        }
                        else if (lastUsage != null)
                        {
                            dInput = JsonHelper.GetLong(lastUsage, "input_tokens");
                            dCached = JsonHelper.GetLong(lastUsage, "cached_input_tokens");
                            dWrite = JsonHelper.GetLong(lastUsage, "cache_write_input_tokens");
                            dOutput = JsonHelper.GetLong(lastUsage, "output_tokens");
                        }

                        if (dInput == 0 && dCached == 0 && dWrite == 0 && dOutput == 0) continue;

                        string tsRaw = JsonHelper.GetString(obj, "timestamp");
                        DateTime eventUtc;
                        if (!DateTime.TryParse(tsRaw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out eventUtc))
                            continue;
                        if (eventUtc.ToLocalTime() < todayLocal) continue;

                        long fresh = Math.Max(0, dInput - dCached - dWrite);
                        totalFreshInput += fresh;
                        totalCachedInput += dCached;
                        totalCacheWrite += dWrite;
                        totalOutput += dOutput;
                        requests++;
                    }
                }
            }
            catch
            {
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CodexQuotaAutopilot
{
    internal static class CodexSessionStats
    {
        private struct ModelPrice
        {
            public double Input;
            public double Output;
            public double CacheRead;
            public double CacheWrite;

            public ModelPrice(double input, double output, double cacheRead, double cacheWrite)
            {
                Input = input;
                Output = output;
                CacheRead = cacheRead;
                CacheWrite = cacheWrite;
            }
        }

        private static readonly DateTime UltrafastPromoEndUtc = new DateTime(2027, 3, 1, 8, 0, 0, DateTimeKind.Utc);
        private const long LongContextThreshold = 272000;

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
                double costUsd = 0.0;

                foreach (string dir in dirs)
                {
                    if (!Directory.Exists(dir)) continue;
                    string[] files;
                    try { files = Directory.GetFiles(dir, "*.jsonl"); }
                    catch { continue; }
                    foreach (string file in files)
                    {
                        if (!seenFiles.Add(file)) continue;
                        ScanFile(file, todayLocal, ref totalFreshInput, ref totalCachedInput, ref totalCacheWrite, ref totalOutput, ref requests, ref costUsd);
                    }
                }

                stats.Requests = requests;
                stats.CostUsd = costUsd;
                stats.RealTokens = totalFreshInput + totalCachedInput + totalCacheWrite + totalOutput;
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
            ref long requests,
            ref double costUsd)
        {
            string currentModel = "gpt-6.1-sol";
            string currentTier = "standard";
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
                        if (line.Length == 0) continue;
                        bool isTurnCtx = line.IndexOf("\"turn_context\"", StringComparison.Ordinal) >= 0;
                        bool isSettings = line.IndexOf("\"thread_settings_applied\"", StringComparison.Ordinal) >= 0;
                        bool isTokenCount = line.IndexOf("\"token_count\"", StringComparison.Ordinal) >= 0;
                        if (!isTurnCtx && !isSettings && !isTokenCount) continue;

                        Dictionary<string, object> obj = JsonHelper.ParseObject(line);
                        if (obj == null) continue;
                        Dictionary<string, object> payload = JsonHelper.GetDict(obj, "payload");
                        if (payload == null) continue;

                        if (isTurnCtx || isSettings)
                        {
                            string model = JsonHelper.GetString(payload, "model");
                            if (!string.IsNullOrEmpty(model)) currentModel = model;
                            if (payload.ContainsKey("service_tier"))
                            {
                                string st = JsonHelper.GetString(payload, "service_tier");
                                currentTier = NormalizeTier(st);
                            }
                            else if (isSettings)
                            {
                                currentTier = "standard";
                            }
                            continue;
                        }

                        if (!isTokenCount) continue;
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
                        costUsd += EstimateCost(currentModel, currentTier, eventUtc, dInput, fresh, dCached, dWrite, dOutput);
                    }
                }
            }
            catch
            {
            }
        }

        private static string NormalizeTier(string tier)
        {
            if (string.IsNullOrEmpty(tier)) return "standard";
            string t = tier.Trim().ToLowerInvariant();
            if (t == "priority" || t == "fast") return "fast";
            if (t == "ultrafast") return "ultrafast";
            return "standard";
        }

        private static string NormalizeModelId(string model)
        {
            if (string.IsNullOrEmpty(model)) return "";
            string m = model.Trim().ToLowerInvariant();
            int slash = m.LastIndexOf('/');
            if (slash >= 0 && slash + 1 < m.Length) m = m.Substring(slash + 1);
            int at = m.IndexOf('@');
            if (at > 0) m = m.Substring(0, at);
            if (m.Length > 11 && m[m.Length - 11] == '-' && char.IsDigit(m[m.Length - 10]))
            {
                m = m.Substring(0, m.Length - 11);
            }
            return m;
        }

        private static ModelPrice LookupPrice(string normModel, out bool supportsTiers)
        {
            supportsTiers = true;
            switch (normModel)
            {
                case "gpt-6.3-astra":
                case "gpt-6.2-astra":
                case "gpt-6-astra":
                    return new ModelPrice(8.0, 40.0, 0.4, 10.0);
                case "gpt-6.2-sol":
                case "gpt-6.1-sol":
                case "gpt-6-sol":
                    return new ModelPrice(2.0, 10.0, 0.1, 2.5);
                case "gpt-6.1-terra":
                    return new ModelPrice(1.0, 5.0, 0.05, 1.25);
                case "gpt-6-luna":
                    return new ModelPrice(0.1, 0.5, 0.01, 0.125);
                default:
                    supportsTiers = false;
                    if (normModel.Contains("mini")) return new ModelPrice(0.25, 2.0, 0.025, 0.0);
                    if (normModel.Contains("pro")) return new ModelPrice(5.0, 20.0, 0.5, 0.0);
                    return new ModelPrice(2.0, 10.0, 0.1, 2.5);
            }
        }

        private static double EstimateCost(string model, string tier, DateTime eventUtc, long totalInput, long fresh, long cached, long cacheWrite, long output)
        {
            string norm = NormalizeModelId(model);
            bool supportsTiers;
            ModelPrice p = LookupPrice(norm, out supportsTiers);

            if (supportsTiers && totalInput > LongContextThreshold)
            {
                p.Input *= 2.0;
                p.Output *= 1.5;
                p.CacheRead *= 2.0;
                p.CacheWrite *= 2.0;
            }

            double mult = 1.0;
            if (supportsTiers)
            {
                if (tier == "fast") mult = 2.0;
                else if (tier == "ultrafast")
                {
                    if ((norm == "gpt-6.2-astra" || norm == "gpt-6.2-sol") && eventUtc < UltrafastPromoEndUtc)
                        mult = 3.0;
                    else if (norm == "gpt-6.2-astra" || norm == "gpt-6.2-sol" || norm == "gpt-6.1-sol" || norm == "gpt-6-astra")
                        mult = 6.0;
                }
            }

            double usd = (fresh * p.Input + cached * p.CacheRead + cacheWrite * p.CacheWrite + output * p.Output) / 1000000.0;
            return usd * mult;
        }
    }
}

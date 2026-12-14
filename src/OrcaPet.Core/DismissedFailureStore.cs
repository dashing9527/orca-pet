using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace OrcaPet.Core
{
    public class DismissedFailureRecord
    {
        public string Id { get; set; }
        public string WorkspaceName { get; set; }
        public string WorktreeId { get; set; }
        public string ErrorSummary { get; set; }
        public long At { get; set; }
        public long DismissedAt { get; set; }
    }

    /// <summary>
    /// Shared local persistence for dismissed failure reminders (stored alongside state.json).
    /// Does not modify state.json schema or orca-pet.cfg keys.
    /// </summary>
    public static class DismissedFailureStore
    {
        public const string FileName = "dismissed-failures.json";
        public const int MaxRecords = 50;

        public static string ResolvePath(string stateFilePath)
        {
            string resolvedState = StateFileWatcher.ResolveStatePath(stateFilePath);
            string dir = Path.GetDirectoryName(resolvedState);
            if (string.IsNullOrWhiteSpace(dir))
                dir = RuntimeLogger.GetBaseDirectory();
            return Path.Combine(dir, FileName);
        }

        /// <summary>
        /// Loads dismissed failure records.
        /// Returns an empty list when the file does not exist; returns null when the file
        /// exists but cannot be read or parsed (callers must keep in-memory state and avoid overwriting).
        /// </summary>
        public static List<DismissedFailureRecord> Load(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return new List<DismissedFailureRecord>();

            string json = null;
            Exception lastReadEx = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    json = sr.ReadToEnd();
                    lastReadEx = null;
                    break;
                }
                catch (FileNotFoundException)
                {
                    return new List<DismissedFailureRecord>();
                }
                catch (Exception ex)
                {
                    lastReadEx = ex;
                    Thread.Sleep(30);
                }
            }

            if (json == null)
            {
                RuntimeLogger.Warn($"DismissedFailureStore.Load failed to read '{filePath}': {lastReadEx?.Message}");
                return null;
            }

            if (string.IsNullOrWhiteSpace(json))
            {
                RuntimeLogger.Warn($"DismissedFailureStore.Load encountered empty file '{filePath}', preserving in-memory state.");
                return null;
            }

            var result = new List<DismissedFailureRecord>();
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    RuntimeLogger.Warn($"DismissedFailureStore.Load invalid root in '{filePath}', preserving in-memory state.");
                    return null;
                }
                if (!root.TryGetProperty("items", out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                {
                    RuntimeLogger.Warn($"DismissedFailureStore.Load missing items array in '{filePath}', preserving in-memory state.");
                    return null;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (JsonElement el in items.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string id = GetStr(el, "id").Trim();
                    if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;

                    result.Add(new DismissedFailureRecord
                    {
                        Id = id,
                        WorkspaceName = GetStr(el, "workspaceName"),
                        WorktreeId = GetStr(el, "worktreeId"),
                        ErrorSummary = GetStr(el, "errorSummary"),
                        At = GetLong(el, "at"),
                        DismissedAt = GetLong(el, "dismissedAt")
                    });
                    if (result.Count >= MaxRecords) break;
                }
            }
            catch (Exception ex)
            {
                RuntimeLogger.Warn($"DismissedFailureStore.Load parse error in '{filePath}': {ex.Message}");
                return null;
            }

            return result;
        }

        public static bool MergeAndSave(string filePath, IReadOnlyList<DismissedFailureRecord> additions, out List<DismissedFailureRecord> mergedResult)
        {
            mergedResult = null;
            if (string.IsNullOrWhiteSpace(filePath)) return false;

            List<DismissedFailureRecord> disk = Load(filePath);
            if (disk == null)
            {
                RuntimeLogger.Warn($"DismissedFailureStore.MergeAndSave aborted because existing file '{filePath}' could not be read safely.");
                return false;
            }

            var combined = new List<DismissedFailureRecord>();
            if (additions != null) combined.AddRange(additions);
            combined.AddRange(disk);

            if (!Save(filePath, combined))
                return false;

            mergedResult = NormalizeRecords(combined);
            return true;
        }

        public static bool Save(string filePath, IReadOnlyList<DismissedFailureRecord> records)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return false;

            try
            {
                List<DismissedFailureRecord> deduped = NormalizeRecords(records);

                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                using var ms = new MemoryStream();
                using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteNumber("updatedAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    writer.WriteStartArray("items");
                    for (int i = 0; i < deduped.Count; i++)
                    {
                        var item = deduped[i];
                        writer.WriteStartObject();
                        writer.WriteString("id", item.Id);
                        writer.WriteString("workspaceName", item.WorkspaceName ?? "");
                        writer.WriteString("worktreeId", item.WorktreeId ?? "");
                        writer.WriteString("errorSummary", item.ErrorSummary ?? "");
                        writer.WriteNumber("at", item.At);
                        writer.WriteNumber("dismissedAt", item.DismissedAt);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                string content = Encoding.UTF8.GetString(ms.ToArray());
                string tmpPath = filePath + ".tmp." + Process.GetCurrentProcess().Id;
                Exception lastWriteEx = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        File.WriteAllText(tmpPath, content, new UTF8Encoding(false));
                        if (File.Exists(filePath))
                            File.Replace(tmpPath, filePath, null);
                        else
                            File.Move(tmpPath, filePath);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        lastWriteEx = ex;
                        Thread.Sleep(30);
                    }
                }
                try { File.Delete(tmpPath); } catch { }
                RuntimeLogger.Warn($"DismissedFailureStore.Save failed for '{filePath}': {lastWriteEx?.Message}");
                return false;
            }
            catch (Exception ex)
            {
                RuntimeLogger.Warn($"DismissedFailureStore.Save failed for '{filePath}': {ex.Message}");
                return false;
            }
        }

        private static List<DismissedFailureRecord> NormalizeRecords(IReadOnlyList<DismissedFailureRecord> records)
        {
            var deduped = new List<DismissedFailureRecord>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (records != null)
            {
                for (int i = 0; i < records.Count; i++)
                {
                    var r = records[i];
                    if (r == null || string.IsNullOrWhiteSpace(r.Id)) continue;
                    string id = r.Id.Trim();
                    if (!seen.Add(id)) continue;
                    deduped.Add(new DismissedFailureRecord
                    {
                        Id = id,
                        WorkspaceName = r.WorkspaceName ?? "",
                        WorktreeId = r.WorktreeId ?? "",
                        ErrorSummary = r.ErrorSummary ?? "",
                        At = r.At,
                        DismissedAt = r.DismissedAt > 0 ? r.DismissedAt : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    });
                }
            }

            deduped.Sort((a, b) => b.DismissedAt.CompareTo(a.DismissedAt));
            if (deduped.Count > MaxRecords)
                deduped.RemoveRange(MaxRecords, deduped.Count - MaxRecords);
            return deduped;
        }

        private static string GetStr(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined)
                return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString();
            return "";
        }

        private static long GetLong(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out long v)) return v;
                if (el.TryGetDouble(out double d)) return (long)d;
            }
            return 0;
        }
    }
}

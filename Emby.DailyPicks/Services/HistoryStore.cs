using System;
using System.Collections.Generic;
using System.IO;
using Emby.DailyPicks.Engine;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class DailyPicksHistoryDocument
    {
        public Dictionary<string, RuleHistory> Rules { get; set; } =
            new Dictionary<string, RuleHistory>(StringComparer.OrdinalIgnoreCase);
    }

    public class HistoryStore
    {
        private readonly string _filePath;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly object _syncLock = new object();

        public HistoryStore(string filePath, IJsonSerializer jsonSerializer)
        {
            _filePath = filePath;
            _jsonSerializer = jsonSerializer;
        }

        public DailyPicksHistoryDocument Load()
        {
            lock (_syncLock)
            {
                try
                {
                    if (!File.Exists(_filePath))
                    {
                        return new DailyPicksHistoryDocument();
                    }

                    var text = File.ReadAllText(_filePath);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        return new DailyPicksHistoryDocument();
                    }

                    var doc = _jsonSerializer.DeserializeFromString<DailyPicksHistoryDocument>(text);
                    if (doc == null)
                    {
                        return new DailyPicksHistoryDocument();
                    }

                    if (doc.Rules == null)
                    {
                        doc.Rules = new Dictionary<string, RuleHistory>(StringComparer.OrdinalIgnoreCase);
                    }

                    return doc;
                }
                catch
                {
                    return new DailyPicksHistoryDocument();
                }
            }
        }

        public void Save(DailyPicksHistoryDocument doc)
        {
            if (doc == null)
            {
                return;
            }

            lock (_syncLock)
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var tmpPath = _filePath + ".tmp";
                var json = _jsonSerializer.SerializeToString(doc);
                File.WriteAllText(tmpPath, json);
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }

                File.Move(tmpPath, _filePath);
            }
        }
    }
}

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Numerics;
using CriticalCommonLib.Helpers;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using Dalamud.Utility.Signatures;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using LuminaSupplemental.Excel.Model;

namespace CriticalCommonLib.Services
{
    public class MobTracker : IMobTracker
    {
        private readonly IGameInteropProvider _gameInteropProvider;
        private readonly IFramework _framework;
        private readonly IPluginLog _pluginLog;
        private readonly IClientState _clientState;
        private readonly ExcelSheet<BNpcName> _bNpcNameSheet;
        private readonly ExcelSheet<TerritoryType> _territoryTypeSheet;

        public MobTracker(IGameInteropProvider gameInteropProvider, IFramework framework, IPluginLog pluginLog,
            IClientState clientState, ExcelSheet<BNpcName> bNpcNameSheet, ExcelSheet<TerritoryType> territoryTypeSheet)
        {
            pluginLog.Verbose("Creating {type} ({this})", GetType().Name, this);
            _gameInteropProvider = gameInteropProvider;
            _framework = framework;
            _pluginLog = pluginLog;
            _clientState = clientState;
            _bNpcNameSheet = bNpcNameSheet;
            _territoryTypeSheet = territoryTypeSheet;
            framework.RunOnFrameworkThread(() =>
            {
                var loadTimer = LoadTimer.Start();
                _gameInteropProvider.InitializeFromAttributes(this);
                _pluginLog.Information($"[LoadDiag] MobTracker 框架執行緒初始化（特徵碼＋hook）{loadTimer}");
            });
        }

        private bool _enabled;

        public bool Enabled => _enabled;

        public void Enable()
        {
            _enabled = true;
            _framework.RunOnFrameworkThread(() =>
            {
                _npcSpawnHook?.Enable();
            });
        }

        public void Disable()
        {
            _enabled = false;
            _framework.RunOnFrameworkThread(() =>
            {
                _npcSpawnHook?.Disable();
            });
        }

        private Dictionary<uint, Dictionary<uint, List<MobSpawnPosition>>> positions = new Dictionary<uint, Dictionary<uint, List<MobSpawnPosition>>>();

        private unsafe delegate void* NpcSpawnData(int* a1, int a2, int* a3);

        [Signature("48 89 5C 24 ?? 57 48 83 EC 30 49 8B F8 48 C7 44 24 ?? ?? ?? ?? ?? 4C 8B CF 41 B8 ?? ?? ?? ?? 48 8B D9 E8 ?? ?? ?? ?? 84 C0 74 60", DetourName = nameof(NpcSpawnDetour), UseFlags = SignatureUseFlags.Hook)]
        private readonly Hook<NpcSpawnData>? _npcSpawnHook = null;

        public void AddEntry(MobSpawnPosition spawnPosition)
        {
            positions.TryAdd(spawnPosition.TerritoryTypeId, new Dictionary<uint, List<MobSpawnPosition>>());
            positions[spawnPosition.TerritoryTypeId].TryAdd(spawnPosition.BNpcNameId, new List<MobSpawnPosition>());
            //Store
            var existingPositions = positions[spawnPosition.TerritoryTypeId][spawnPosition.BNpcNameId];
            if (!existingPositions.Any(c => WithinRange(spawnPosition.Position, c.Position, maxRange)))
            {
                existingPositions.Add(spawnPosition);
            }
        }

        // 讀寫期間暫停 hook，結束後恢復呼叫前的狀態：開關只由設定同步決定，載入／匯出不會把關著的 hook 打開。
        public void SetEntries(List<MobSpawnPosition> spawnPositions)
        {
            var wasEnabled = _enabled;
            Disable();
            positions = spawnPositions.GroupBy(c => c.TerritoryTypeId).ToDictionary(c => c.Key, c => c.GroupBy(d => d.BNpcNameId).ToDictionary(c => c.Key, c => c.ToList()));
            if (wasEnabled)
            {
                Enable();
            }
        }

        public List<MobSpawnPosition> GetEntries()
        {
            var wasEnabled = _enabled;
            Disable();
            var newPositions = positions.SelectMany(c => c.Value.SelectMany(d => d.Value.Select(e => e))).ToList();
            if (wasEnabled)
            {
                Enable();
            }
            return newPositions;
        }

        private const float maxRange = 1.0f;

        private bool WithinRange(Vector3 pointA, Vector3 pointB, float maxRange)
        {
            RectangleF recA = new RectangleF( new PointF(pointA.X - maxRange, pointA.Y - maxRange), new SizeF(maxRange,maxRange));
            RectangleF recB = new RectangleF( new PointF(pointB.X - maxRange, pointB.Y - maxRange), new SizeF(maxRange,maxRange));
            return recA.IntersectsWith(recB);
        }

        private unsafe void* NpcSpawnDetour(int* a1, int seq, int* a3)
        {
            try
            {
                if (a3 != null)
                {
                    var ptr = (IntPtr)a3;
                    var npcSpawnInfo = NetworkDecoder.DecodeNpcSpawn(ptr);
                    var bNpcName = _bNpcNameSheet.GetRowOrDefault(npcSpawnInfo.bNpcName);
                    if (bNpcName != null)
                    {
                        var map = _territoryTypeSheet.GetRowOrDefault(_clientState.TerritoryType)?.Map.ValueNullable;
                        if (map != null)
                        {
                            var newPos = Utils.WorldToMap(npcSpawnInfo.pos, map.Value.SizeFactor,
                                map.Value.OffsetX, map.Value.OffsetY);
                            MobSpawnPosition mobSpawnPosition = new MobSpawnPosition(npcSpawnInfo.bNpcBase,
                                npcSpawnInfo.bNpcName, _clientState.TerritoryType, newPos,
                                npcSpawnInfo.subtype);
                            AddEntry(mobSpawnPosition);
                        }
                    }
                }
                else
                {
                    _pluginLog.Error("a3 is null");
                }
            }
            catch (Exception e)
            {
                _pluginLog.Error(e, "shits broke yo");
            }
            return _npcSpawnHook!.Original(a1, seq, a3);
        }

        private bool _disposed;
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        // 這次載入沒讀進來的檔：第一次覆寫前先另存原檔，另存不成就不寫。
        private string? _unreadPath;

        /// <summary>先寫同目錄的 <c>.tmp</c>、落盤後才取代正式檔；任何一步失敗回 false，正式檔保持原內容。</summary>
        public bool SaveCsv(string filePath, List<MobSpawnPosition> positions)
        {
            var tempPath = filePath + ".tmp";
            try
            {
                if (_unreadPath == filePath)
                {
                    if (File.Exists(filePath))
                    {
                        var backup = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss-fff}";
                        File.Copy(filePath, backup);
                        _pluginLog.Information($"先前沒讀進來的怪物出現位置記錄已另存為 {Path.GetFileName(backup)}。");
                    }

                    _unreadPath = null;
                }

                using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fileStream))
                using (var csvWriter = new CSVFile.CSVWriter(writer))
                {
                    csvWriter.WriteLine(MobSpawnPosition.GetHeaders());
                    foreach (var position in positions)
                    {
                        csvWriter.WriteLine(position.ToCsv());
                    }

                    writer.Flush();
                    fileStream.Flush(true);
                }

                File.Move(tempPath, filePath, true);
                return true;
            }
            catch (Exception ex)
            {
                _pluginLog.Error(ex, "怪物出現位置記錄存檔失敗，原本的檔案保持不變。");
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception)
                {
                    // 刻意不處理：刪不掉的暫存檔下一次寫入會覆寫。
                }

                return false;
            }
        }

        public List<MobSpawnPosition> LoadCsv(string filePath, out bool success)
        {
            success = false;
            if (File.Exists(filePath))
            {
                try
                {
                    var csvReader = CSVFile.CSVReader.FromString(File.ReadAllText(filePath));
                    var items = new List<MobSpawnPosition>();
                    foreach (var line in csvReader.Lines())
                    {
                        MobSpawnPosition item = new MobSpawnPosition();
                        item.FromCsv(line);
                        items.Add(item);
                    }

                    success = true;
                    return items;
                }
                catch (Exception ex)
                {
                    _unreadPath = filePath;
                    _pluginLog.Error(ex, "怪物出現位置記錄讀取失敗，這次從空的開始；之後存檔前會先另存原檔，另存不成就不覆寫。");
                }
            }

            return new List<MobSpawnPosition>();
        }


        public void ClearSavedData()
        {

        }

        private void Dispose(bool disposing)
        {
            if(!_disposed && disposing)
            {
                _pluginLog?.Verbose("Disposing {type} ({this})", GetType().Name, this);
                _npcSpawnHook?.Dispose();
            }
            _disposed = true;
        }
    }
}
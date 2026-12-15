using System;
using CriticalCommonLib.Interfaces;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;

namespace CriticalCommonLib.Ipc;

using Dalamud.Plugin;

public class TeleporterIpc : ITeleporterIpc
{
    private bool _isAvailable;
    private long _timeSinceLastCheck;

    public bool IsAvailable
    {
        get
        {
            if (this._lifestreamTeleport?.HasFunction == true)
            {
                return true;
            }

            if (this._timeSinceLastCheck + 5000 > Environment.TickCount64)
            {
                return this._isAvailable;
            }

            try
            {
                this._consumerMessageSetting.InvokeFunc();
                this._isAvailable = true;
                this._timeSinceLastCheck = Environment.TickCount64;
            }
            catch
            {
                this._isAvailable = false;
            }

            return this._isAvailable;
        }
    }

    private ICallGateSubscriber<bool> _consumerMessageSetting = null!;
    private ICallGateSubscriber<uint, byte, bool> _consumerTeleport = null!;
    // 型別須與 Lifestream 的 IPCProvider.Teleport(uint, byte) -> bool 逐字一致（同名改型別＝IpcTypeMismatchError）。
    private ICallGateSubscriber<uint, byte, bool>? _lifestreamTeleport;
    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly IChatGui _chatGui;
    private readonly IPluginLog _pluginLog;

    private void Subscribe()
    {
        try
        {
            this._lifestreamTeleport = _pluginInterface.GetIpcSubscriber<uint, byte, bool>("Lifestream.Teleport");
        }
        catch (Exception ex)
        {
            _pluginLog.Debug($"Failed to subscribe to Lifestream\nReason: {ex}");
        }

        try
        {
            this._consumerTeleport = _pluginInterface.GetIpcSubscriber<uint, byte, bool>("Teleport");
            this._consumerMessageSetting = _pluginInterface.GetIpcSubscriber<bool>("Teleport.ChatMessage");
        }
        catch (Exception ex)
        {
            _pluginLog.Debug($"Failed to subscribe to Teleporter\nReason: {ex}");
        }
    }

    public TeleporterIpc(IDalamudPluginInterface pluginInterface, IChatGui chatGui, IPluginLog pluginLog)
    {
        _pluginInterface = pluginInterface;
        _chatGui = chatGui;
        _pluginLog = pluginLog;
        this.Subscribe();
    }

    public bool Teleport(uint aetheryteId)
    {
        // Lifestream 優先，只有它沒載入才退回 Teleporter；回 false＝載入了但這次做不到（原因 Lifestream 自己記 log），不改走 Teleporter。
        if (this._lifestreamTeleport != null)
        {
            try
            {
                if (this._lifestreamTeleport.InvokeFunc(aetheryteId, 0))
                {
                    return true;
                }
                _chatGui.PrintError("Lifestream 沒有送出傳送（可能正在戰鬥、詠唱，或還沒共鳴這個乙太之光）。");
                return false;
            }
            catch (IpcNotReadyError)
            {
                // Lifestream 沒載入：往下退回 Teleporter。
            }
            catch (Exception ex)
            {
                _pluginLog.Warning($"Failed to call Lifestream.Teleport IPC\nReason: {ex}");
                _chatGui.PrintError("Lifestream 傳送呼叫失敗。");
                return false;
            }
        }

        try
        {
            return this._consumerTeleport.InvokeFunc(aetheryteId, 0);
        }
        catch (IpcNotReadyError)
        {
            _chatGui.PrintError("傳送需要 Lifestream 插件（或 Teleporter 插件）。");
            return false;
        }
        catch(Exception ex)
        {
            _pluginLog.Debug($"Failed to call Teleporter IPC\nReason: {ex}");
            _chatGui.PrintError("Teleporter plugin is not responding.");
            return false;
        }
    }
}
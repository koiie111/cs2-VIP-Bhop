using System.Numerics;
using System.Diagnostics;
using System.Reflection;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Admin;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Entities;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;
using VipCoreApi;
using static VipCoreApi.IVipCoreApi;

namespace VIP_Bhop;

public class VIP_Bhop : BasePlugin
{
    public override string ModuleAuthor => "thesamefabius, koiie111";
    public override string ModuleName => "[VIP] Bhop (native cvars)";
    public override string ModuleVersion => "v2.6.4";

    private Bhop? _bhop;
    private IVipCoreApi? _api;

    private PluginCapability<IVipCoreApi> PluginCapability { get; } = new("vipcore:core");

    public override void OnAllPluginsLoaded(bool hotReload)
    {
        _api = PluginCapability.Get();
        if (_api == null) return;

        _bhop = new Bhop(this, _api);
        if (!_bhop.IsWorking)
        {
            _bhop.Dispose();
            _bhop = null;
            return;
        }

        try
        {
            _api.RegisterFeature(_bhop);
        }
        catch
        {
            Unload(hotReload);
            throw;
        }
    }

    public override void Unload(bool hotReload)
    {
        if (_bhop == null) return;

        try
        {
            _api?.UnRegisterFeature(_bhop);
        }
        finally
        {
            _bhop.Dispose();
        }
    }
}

/*
 * How it works (same approach as cs2kz-metamod autobhop style):
 *  1. FCVAR_REPLICATED is removed from sv_autobunnyhopping / sv_enablebunnyhopping, so the server
 *     never broadcasts these cvars to everyone.
 *  2. Each client gets its own value via CNETMsg_SetConVar (ReplicateConVar -> single recipient):
 *     VIP with active bhop gets "true", everyone else gets the real server value.
 *  3. Server-side, at every per-player entry point (ProcessUsercmds -> OnSimulateUserCommands ->
 *     ProcessMovement) the global value is written directly to memory (no change callbacks / broadcasts):
 *     "true" for a VIP, the real value for everyone else. The plugin never calls game functions itself and
 *     never skips them (doing so re-ran VIP commands on CSS 1.0.375+/KHook: speedhack, teleports), and
 *     does not rely on post hooks (they do not fire there).
 * Client prediction and server movement agree -> native bhop without sticking or jitter.
 */
public unsafe class Bhop : VipFeatureBase, IDisposable
{
    public override string Feature => "Bhop";

    private const string AutoBhopName = "sv_autobunnyhopping";
    private const string EnableBhopName = "sv_enablebunnyhopping";

    // Keys in addons/counterstrikesharp/gamedata/vip_bhop.json
    private const string ProcessMovementKey = "VIP_Bhop_CCSPlayer_MovementServices_ProcessMovement";
    private const string SimulateUserCommandsKey = "VIP_Bhop_CBasePlayerController_OnSimulateUserCommands";
    private const string ProcessUsercmdsKey = "VIP_Bhop_CCSPlayerController_ProcessUsercmds";
    private const string SetupMoveKey = "VIP_Bhop_CCSPlayer_MovementServices_SetupMove";

    private readonly VIP_Bhop _plugin;
    private readonly PlayerState[] _states = new PlayerState[65];
    private readonly BhopActivationQueue _activations;

    private readonly ConVar? _autoBhop;
    private readonly ConVar? _enableBhop;
    private ConVarFlags? _autoBhopFlags;
    private ConVarFlags? _enableBhopFlags;

    private MemoryFunctionVoid<IntPtr, IntPtr>? _processMovement;
    private MemoryFunctionVoid<IntPtr>? _simulateUserCommands;
    private MemoryFunctionVoid<IntPtr, IntPtr, IntPtr>? _setupMove;

    // ProcessUsercmds returns a pointer. A narrower managed return type corrupts the result.
    private MemoryFunctionWithReturn<IntPtr, IntPtr, int, bool, float, IntPtr>? _processUsercmds;
    private MemoryFunctionVoid<CCSPlayerPawnBase>? _postThink;

    private readonly HashSet<int> _connected = new(65);
    private readonly HashSet<int> _candidates = new(65);
    private readonly List<int> _pendingSync = new(65);

    // Only living, eligible VIPs are indexed here. The owner is a specific connection, not just a slot.
    private readonly Dictionary<IntPtr, PlayerState> _activeServices = new(65);
    private readonly Dictionary<IntPtr, PlayerState> _activeControllers = new(65);
    private readonly Dictionary<IntPtr, PlayerState> _activePawns = new(65);

    private BhopCvar _auto;
    private BhopCvar _enable;
    private bool _mapReady;
    private bool _cvarAccessLost;
    private bool _seedClients = true;
    private bool _disposed;
    private int _round;
    private EventInfo? _featureStateSet;
    private EventInfo? _availabilityChanged;

    private bool _sampleRequested;
    private HookSample? _sample;
    private HookSample? _lastSample;
    private readonly Dictionary<IntPtr, int> _controllerSlots = new(65);
    private readonly Dictionary<IntPtr, int> _serviceSlots = new(65);
    private readonly Dictionary<IntPtr, int> _pawnSlots = new(65);

    private int _traceTicksLeft;
    private readonly List<string> _trace = new(4);
    private System.Text.StringBuilder? _traceLine;

    public Bhop(VIP_Bhop plugin, IVipCoreApi api) : base(api)
    {
        _plugin = plugin;
        _activations = new BhopActivationQueue(_states.Length);
        for (var i = 0; i < _states.Length; i++) _states[i] = new PlayerState();

        _autoBhop = ConVar.Find(AutoBhopName);
        _enableBhop = ConVar.Find(EnableBhopName);
        if (_autoBhop == null || _enableBhop == null)
        {
            plugin.Logger.LogError("[VIP Bhop] Required cvars were not found");
            return;
        }

        try
        {
            if (!TryRefreshTickCvarPointers(validateTypes: true)) return;
            _auto.Capture();
            _enable.Capture();

            var simulate = new MemoryFunctionVoid<IntPtr>(GameData.GetSignature(SimulateUserCommandsKey));
            var setup = new MemoryFunctionVoid<IntPtr, IntPtr, IntPtr>(GameData.GetSignature(SetupMoveKey));
            var movement = new MemoryFunctionVoid<IntPtr, IntPtr>(GameData.GetSignature(ProcessMovementKey));
            simulate.Hook(SimulateUserCommandsPre, HookMode.Pre);
            _simulateUserCommands = simulate;
            setup.Hook(SetupMovePre, HookMode.Pre);
            _setupMove = setup;
            movement.Hook(ProcessMovementPre, HookMode.Pre);
            _processMovement = movement;

            InstallOptionalHooks();

            _autoBhopFlags = _autoBhop.Flags;
            _autoBhop.Flags = _autoBhopFlags.Value & ~ConVarFlags.FCVAR_REPLICATED;
            _enableBhopFlags = _enableBhop.Flags;
            _enableBhop.Flags = _enableBhopFlags.Value & ~ConVarFlags.FCVAR_REPLICATED;

            plugin.RegisterListener<Listeners.OnClientConnected>(ResetState);
            plugin.RegisterListener<Listeners.OnClientPutInServer>(QueueSync);
            plugin.RegisterListener<Listeners.OnClientDisconnect>(ResetState);
            plugin.RegisterListener<Listeners.OnClientDisconnectPost>(ResetState);
            plugin.RegisterListener<Listeners.OnEntityDeleted>(OnEntityDeleted);
            plugin.RegisterListener<Listeners.OnTick>(OnTick);
            plugin.RegisterListener<Listeners.OnMapStart>(OnMapStart);
            plugin.RegisterListener<Listeners.OnMapEnd>(OnMapEnd);
            plugin.RegisterListener<Listeners.OnServerPostEntityThink>(OnPostEntityThink);
            plugin.RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
            plugin.RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawned);
            plugin.RegisterEventHandler<EventRoundStart>(OnRoundStart);
            plugin.RegisterEventHandler<EventRoundFreezeEnd>(OnFreezeEnd);

            // These notifications are optional extensions to the original VIP Core API.
            var coreType = api.GetType();
            _featureStateSet = coreType.GetInterface("VipCoreApi.IVipFeatureStateApi")?.GetEvent("PlayerFeatureStateSet");
            _availabilityChanged = coreType.GetInterface("VipCoreApi.IVipFeatureAvailabilityApi")?.GetEvent("FeatureAvailabilityChanged");
            _featureStateSet?.AddEventHandler(api, (Action<CCSPlayerController, string, FeatureState>)OnFeatureStateSet);
            _availabilityChanged?.AddEventHandler(api, (Action)RefreshPlayers);
            _mapReady = true;
        }
        catch (Exception e)
        {
            plugin.Logger.LogError(e, "[VIP Bhop] Initialization failed. Check required signatures in gamedata/vip_bhop.json");
            Dispose();
            return;
        }

        plugin.AddCommand("css_vipbhop_status", "VIP Bhop diagnostics ([sample], console or @css/root)", OnStatusCommand);
        plugin.AddCommand("css_vipbhop_trace", "VIP Bhop: hook call order for 3 ticks (console or @css/root)", OnTraceCommand);
        plugin.Logger.LogInformation(
            "[VIP Bhop] {Version} loaded: OnSimulateUserCommands+SetupMove+ProcessMovement OK, ProcessUsercmds {Usercmds}, PostThink {PostThink}",
            plugin.ModuleVersion, _processUsercmds != null ? "OK" : "NOT FOUND", _postThink != null ? "OK" : "NOT FOUND");
    }

    private void InstallOptionalHooks()
    {
        try
        {
            var usercmds = new MemoryFunctionWithReturn<IntPtr, IntPtr, int, bool, float, IntPtr>(
                GameData.GetSignature(ProcessUsercmdsKey));
            usercmds.Hook(ProcessUsercmdsPre, HookMode.Pre);
            _processUsercmds = usercmds;
        }
        catch (Exception e)
        {
            _plugin.Logger.LogWarning(e, "[VIP Bhop] {Key} unavailable. VIPs may stick and per-player isolation may be incomplete",
                ProcessUsercmdsKey);
        }

        try
        {
            var postThink = VirtualFunctions.CCSPlayerPawnBase_PostThinkFunc;
            postThink.Hook(PostThinkPre, HookMode.Pre);
            _postThink = postThink;
        }
        catch (Exception e)
        {
            _plugin.Logger.LogWarning(e, "[VIP Bhop] CCSPlayerPawnBase_PostThink hook failed");
        }
    }

    internal bool IsWorking => !_disposed && _processMovement != null;

    private static bool* GetTickAddress(ConVar cvar, bool* previous, bool validateType, ref Exception? error)
    {
        try
        {
            var address = (bool*)NativeAPI.GetConvarValueAddress(cvar.AccessIndex);
            if (address != null && (validateType || address != previous) && cvar.Type != ConVarType.Bool)
                return null;
            return address;
        }
        catch (Exception e)
        {
            error ??= e;
            return null;
        }
    }

    private bool TryRefreshTickCvarPointers(bool validateTypes = false)
    {
        // A failed map-start check must be retried even if the addresses did not change.
        validateTypes |= _cvarAccessLost;
        Exception? error = null;
        var auto = GetTickAddress(_autoBhop!, _auto.Address, validateTypes, ref error);
        var enable = GetTickAddress(_enableBhop!, _enable.Address, validateTypes, ref error);
        if (auto != null && enable != null)
        {
            if (auto != _auto.Address) _auto.SetAddress(auto);
            if (enable != _enable.Address) _enable.SetAddress(enable);
            _cvarAccessLost = false;
            return true;
        }

        // A missing address may become available again. Keep its ownership information
        // but only restore cvars whose address CounterStrikeSharp just confirmed.
        if (auto != null && auto == _auto.Address) _auto.Restore();
        if (enable != null && enable == _enable.Address) _enable.Restore();
        if (!IsWorking)
            _plugin.Logger.LogError(error, "[VIP Bhop] Cannot access both bhop cvars as booleans");
        else if (!_cvarAccessLost)
            _plugin.Logger.LogWarning(error, "[VIP Bhop] Paused server overrides until both boolean cvars are available");
        _cvarAccessLost = true;
        return false;
    }

    private void OnMapStart(string map)
    {
        if (!IsWorking) return;
        _mapReady = true;
        _seedClients = true;
        if (!TryRefreshTickCvarPointers(validateTypes: true)) return;

        RestoreCvars();
        _auto.Capture();
        _enable.Capture();
    }

    private void OnMapEnd()
    {
        RestoreCvars();
        _mapReady = false;
        _round++;
        _activations.Clear();
        StopTrace();
        _sampleRequested = false;
        _sample = null;
        _lastSample = null;
        _controllerSlots.Clear();
        for (var slot = 0; slot < _states.Length; slot++)
            ResetState(slot);
        _pendingSync.Clear();
    }

    private PlayerState? GetState(CCSPlayerController player)
    {
        if (player is not { IsValid: true, IsBot: false, IsHLTV: false }) return null;
        var slot = player.Slot;
        if ((uint)slot >= _states.Length) return null;

        var identity = player.EntityHandle.Raw;
        var state = _states[slot];
        if (state.ControllerId is { } previous && previous != identity)
        {
            ResetState(slot);
            state = _states[slot];
        }

        state.ControllerId = identity;
        return state;
    }

    public override void OnPlayerLoaded(CCSPlayerController player, string group) => RefreshPlayer(player);

    public override void OnPlayerRemoved(CCSPlayerController player, string group)
    {
        if (!_mapReady || GetState(player) is not { } state) return;
        state.Generation++;
        _activations.Cancel(player.Slot);
        state.Enabled = false;
        state.Active = false;
        UpdateEligibility(player.Slot, state);
    }

    public override void OnSelectItem(CCSPlayerController player, FeatureState state) => RefreshPlayer(player);

    private void OnFeatureStateSet(CCSPlayerController player, string feature, FeatureState state)
    {
        if (feature == Feature) RefreshPlayer(player);
    }

    private void RefreshPlayer(CCSPlayerController player)
    {
        if (_mapReady && GetState(player) is { } state)
            RefreshPlayer(player, state, GetGameRules());
    }

    private void RefreshPlayer(CCSPlayerController player, PlayerState state, CCSGameRules? rules, float? currentTime = null)
    {
        var slot = player.Slot;
        var generation = ++state.Generation;
        _activations.Cancel(slot);
        state.Enabled = IsClientVip(player) && PlayerHasFeature(player) &&
            GetPlayerFeatureState(player) == FeatureState.Enabled;
        state.Active = false;
        if (state.Enabled && rules != null)
        {
            var settings = GetFeatureValue<BhopSettings>(player);
            state.MaxSpeed = settings.MaxSpeed;
            var roundStart = rules.RoundStartTime;
            var delay = BhopActivation.Remaining(rules.WarmupPeriod, rules.FreezePeriod,
                roundStart, currentTime ?? Server.CurrentTime, settings.Timer);
            state.Active = delay == 0;
            if (delay is > 0)
            {
                player.PrintToChat(GetTranslatedText("vip.Prefix") + " " + GetTranslatedText("bhop.TimeToActivation", Math.Ceiling(delay.Value)));
                _activations.Schedule(slot, new PendingBhopActivation(
                    state, _round, generation, roundStart + Math.Max(0, settings.Timer)));
            }
        }
        UpdateEligibility(slot, state);
    }

    private void UpdateEligibility(int slot, PlayerState state)
    {
        if (state.WantsBhop)
            _candidates.Add(slot);
        else
        {
            _candidates.Remove(slot);
            RemoveMovement(state);
        }

        QueueSync(slot);
    }

    private void QueueSync(int slot)
    {
        if ((uint)slot >= _states.Length || _states[slot].PendingSync || _disposed) return;
        _states[slot].PendingSync = true;
        _pendingSync.Add(slot);
    }

    private void ResetState(int slot)
    {
        if ((uint)slot >= _states.Length || _disposed) return;
        var state = _states[slot];
        _activations.Cancel(slot);
        if (state.PendingSync) _pendingSync.Remove(slot);
        _connected.Remove(slot);
        _candidates.Remove(slot);
        RemoveMovement(state);
        _states[slot] = new PlayerState();
    }

    private HookResult OnPlayerSpawned(EventPlayerSpawn gameEvent, GameEventInfo info)
    {
        if (_candidates.Count != 0 && gameEvent.Userid is { IsValid: true } player &&
            _candidates.Contains(player.Slot))
            RefreshMovement(player, _states[player.Slot]);
        return HookResult.Continue;
    }

    private HookResult OnPlayerDeath(EventPlayerDeath gameEvent, GameEventInfo info)
    {
        if (_activeControllers.Count != 0 && gameEvent.Userid is { IsValid: true } player &&
            _activeControllers.TryGetValue(player.Handle, out var state) && state.ControllerId == player.EntityHandle.Raw)
            RemoveMovement(state);

        return HookResult.Continue;
    }

    private void OnEntityDeleted(CEntityInstance entity)
    {
        if (_activeControllers.Count == 0) return;
        // The entity system may no longer resolve a handle during deletion. The
        // listener itself receives the native address before it can be reused.
        var address = ((NativeObject)entity).Handle;
        if (_activePawns.TryGetValue(address, out var state) || _activeControllers.TryGetValue(address, out state))
            RemoveMovement(state);
    }

    private static void RemoveAddress(Dictionary<IntPtr, PlayerState> index, IntPtr address, PlayerState state)
    {
        if (address != IntPtr.Zero && index.TryGetValue(address, out var owner) && ReferenceEquals(owner, state))
            index.Remove(address);
    }

    private void RemoveMovement(PlayerState state)
    {
        if (state.ControllerAddress == IntPtr.Zero) return;
        RemoveAddress(_activeControllers, state.ControllerAddress, state);
        RemoveAddress(_activePawns, state.PawnAddress, state);
        RemoveAddress(_activeServices, state.ServicesAddress, state);
        state.ControllerAddress = IntPtr.Zero;
        state.WasGrounded = false;
        if (_activeControllers.Count == 0)
            RestoreCvars();
    }

    private void OnTick()
    {
        if (!_mapReady || !TryRefreshTickCvarPointers()) return;
        if (_seedClients)
        {
            // The engine's globals are available on the first tick, even when the
            // plugin was registered before the initial map had finished loading.
            _seedClients = false;
            RefreshPlayers();
        }

        RestoreCvars();
        var baseChanged = _auto.Capture() | _enable.Capture();
        if (baseChanged)
        {
            foreach (var slot in _connected)
                QueueSync(slot);
        }

        ProcessActivations();
        SyncPendingClients();
        foreach (var slot in _candidates)
        {
            var state = _states[slot];
            if (state.MaxSpeed > 0)
                RefreshMovement(Utilities.GetPlayerFromSlot(slot), state);
            else
                RefreshUncappedMovement(state);
        }

        if (_traceTicksLeft > 0) FlushTraceTick();
        if (_sample is { } sample && Server.TickCount - sample.StartTick >= HookSample.DurationTicks)
        {
            sample.ElapsedTicks = Server.TickCount - sample.StartTick;
            _lastSample = sample;
            _sample = null;
            if (_traceLine == null) _controllerSlots.Clear();
            Server.PrintToConsole("[VIP Bhop] sample complete. Run css_vipbhop_status for results.");
        }

        if (_sampleRequested)
        {
            // Start on a tick boundary so the first and last intervals are both complete.
            _sample = new HookSample(Server.TickCount, _states.Length);
            _sampleRequested = false;
        }
        if (_sample != null || _traceLine != null)
            RefreshDiagnosticSlots();
    }

    private void SyncPendingClients()
    {
        // Keep only clients for which PutInServer arrived before the controller was ready.
        for (var i = _pendingSync.Count - 1; i >= 0; i--)
        {
            var slot = _pendingSync[i];
            var player = Utilities.GetPlayerFromSlot(slot);
            if (player is not { IsValid: true, Connected: PlayerConnectedState.Connected }) continue;
            _pendingSync.RemoveAt(i);
            _states[slot].PendingSync = false;
            if (GetState(player) is not { } state) continue;
            _connected.Add(slot);

            if (state.NeedsAutoBhop(_auto.Baseline, out var auto))
            {
                player.ReplicateConVar(AutoBhopName, auto ? "true" : "false");
                state.SentAutoBhop = auto;
            }
            if (state.NeedsEnableBhop(_enable.Baseline, out var enable))
            {
                player.ReplicateConVar(EnableBhopName, enable ? "true" : "false");
                state.SentEnableBhop = enable;
            }
        }
    }

    private void RefreshMovement(CCSPlayerController? player, PlayerState state)
    {
        // The controller's replicated PawnIsAlive can lag a death or respawn by several ticks.
        if (player is not { IsValid: true, Connected: PlayerConnectedState.Connected } ||
            state.ControllerId != player.EntityHandle.Raw ||
            player.PlayerPawn.Value is not { IsValid: true, LifeState: (byte)LifeState_t.LIFE_ALIVE } pawn ||
            pawn.MovementServices is not { } services)
        {
            RemoveMovement(state);
            return;
        }

        var controllerAddress = player.Handle;
        var pawnAddress = pawn.Handle;
        var servicesAddress = services.Handle;
        var pawnId = pawn.EntityHandle.Raw;
        UpdateMovementIndex(state, controllerAddress, pawnAddress, servicesAddress, pawnId);

        if (state.MaxSpeed > 0)
            ClampSpeed(player, pawn, state);
        else
            state.WasGrounded = false;
    }

    private void RefreshUncappedMovement(PlayerState state)
    {
        // Resolve full handles each tick. The schema fields match the typed CSS properties,
        // so the uncapped path can refresh the indexes without constructing entity wrappers.
        if (state.ControllerId is not { } controllerId ||
            EntitySystem.GetEntityByHandle(controllerId) is not { } controller || controller == IntPtr.Zero ||
            Schema.GetRef<PlayerConnectedState>(controller, "CBasePlayerController", "m_iConnected") != PlayerConnectedState.Connected)
        {
            RemoveMovement(state);
            return;
        }

        var pawnId = Schema.GetRef<uint>(controller, "CCSPlayerController", "m_hPlayerPawn");
        if (EntitySystem.GetEntityByHandle(pawnId) is not { } pawn || pawn == IntPtr.Zero ||
            Schema.GetRef<byte>(pawn, "CBaseEntity", "m_lifeState") != (byte)LifeState_t.LIFE_ALIVE)
        {
            RemoveMovement(state);
            return;
        }

        var services = Schema.GetRef<IntPtr>(pawn, "CBasePlayerPawn", "m_pMovementServices");
        if (services == IntPtr.Zero)
        {
            RemoveMovement(state);
            return;
        }

        UpdateMovementIndex(state, controller, pawn, services, pawnId);
        state.WasGrounded = false;
    }

    private void UpdateMovementIndex(PlayerState state, IntPtr controllerAddress, IntPtr pawnAddress,
        IntPtr servicesAddress, uint pawnId)
    {
        if (state.ControllerAddress != controllerAddress || state.PawnAddress != pawnAddress ||
            state.ServicesAddress != servicesAddress || state.PawnId != pawnId)
        {
            RemoveMovement(state);
            state.ControllerAddress = controllerAddress;
            state.PawnAddress = pawnAddress;
            state.ServicesAddress = servicesAddress;
            state.PawnId = pawnId;
            _activeControllers[controllerAddress] = state;
            _activePawns[pawnAddress] = state;
            _activeServices[servicesAddress] = state;
        }
    }

    private HookResult ProcessUsercmdsPre(DynamicHook hook) =>
        ApplyMovement(hook, _activeControllers, HookEntry.Usercmds);
    private HookResult SimulateUserCommandsPre(DynamicHook hook) =>
        ApplyMovement(hook, _activeControllers, HookEntry.Simulate);
    private HookResult SetupMovePre(DynamicHook hook) =>
        ApplyMovement(hook, _activeServices, HookEntry.SetupMove);
    private HookResult ProcessMovementPre(DynamicHook hook) =>
        ApplyMovement(hook, _activeServices, HookEntry.Movement);
    private HookResult PostThinkPre(DynamicHook hook) =>
        ApplyMovement(hook, _activePawns, HookEntry.PostThink);

    // Equivalent to GetParam<IntPtr>(0) without looking up the known argument type.
    private static IntPtr GetMovementAddress(DynamicHook hook) =>
        NativeAPI.DynamicHookGetParam<IntPtr>(hook.Handle, (int)DataType.DATA_TYPE_POINTER, 0);

    private HookResult ApplyMovement(DynamicHook hook, Dictionary<IntPtr, PlayerState> active, HookEntry entry)
    {
        if (!_mapReady || _cvarAccessLost) return HookResult.Continue;
        if (_sample != null || _traceLine != null)
            return ApplyMeasuredMovement(hook, active, entry);

        if (active.Count != 0 && active.ContainsKey(GetMovementAddress(hook)))
            ApplyVipCvars();
        else
            RestoreCvars();
        return HookResult.Continue;
    }

    private HookResult ApplyMeasuredMovement(DynamicHook hook, Dictionary<IntPtr, PlayerState> active, HookEntry entry)
    {
        var sample = _sample;
        var start = sample != null ? Stopwatch.GetTimestamp() : 0;
        var address = GetMovementAddress(hook);
        var vip = active.ContainsKey(address);
        var slots = entry switch
        {
            HookEntry.Usercmds or HookEntry.Simulate => _controllerSlots,
            HookEntry.PostThink => _pawnSlots,
            _ => _serviceSlots
        };

        if (_traceLine is { } line)
        {
            line.Append("USPMT"[(int)entry]);
            if (slots.TryGetValue(address, out var slot)) line.Append(slot);
            else line.Append('?');
            if (vip) line.Append('*');
            line.Append(_auto.Current ? '+' : '-').Append(' ');
        }

        if (vip) ApplyVipCvars();
        else RestoreCvars();

        if (sample != null)
        {
            sample.Calls[(int)entry]++;
            if (vip) sample.VipCalls++;
            if (entry == HookEntry.Simulate && slots.TryGetValue(address, out var slot))
                sample.SimulateBySlot[slot]++;
            sample.HookTime += Stopwatch.GetTimestamp() - start;
        }
        return HookResult.Continue;
    }

    private void ApplyVipCvars()
    {
        _auto.Override();
        _enable.Override();
    }

    private void RestoreCvars()
    {
        if (!_cvarAccessLost && (_auto.Restore() | _enable.Restore()) && _sample is { } sample)
            sample.Restores++;
    }

    private void RefreshDiagnosticSlots()
    {
        _controllerSlots.Clear();
        _serviceSlots.Clear();
        _pawnSlots.Clear();
        foreach (var slot in _connected)
        {
            var player = Utilities.GetPlayerFromSlot(slot);
            if (player is not { IsValid: true, Connected: PlayerConnectedState.Connected }) continue;
            _controllerSlots[player.Handle] = slot;
            if (_sample is { } sample)
            {
                if (sample.ControllerIds[slot] != player.EntityHandle.Raw)
                {
                    sample.ControllerIds[slot] = player.EntityHandle.Raw;
                    sample.TicksBySlot[slot] = 0;
                    sample.SimulateBySlot[slot] = 0;
                }
                sample.TicksBySlot[slot]++;
            }

            if (_traceLine == null || player.PlayerPawn.Value is not { IsValid: true } pawn) continue;
            _pawnSlots[pawn.Handle] = slot;
            if (pawn.MovementServices is { } services) _serviceSlots[services.Handle] = slot;
        }
    }

    private void OnPreEntityThink() => _traceLine?.Append("PRE ");

    private void OnPostEntityThink()
    {
        _traceLine?.Append("POST ");
        RestoreCvars();
    }

    private void FlushTraceTick()
    {
        _trace.Add(_traceLine!.ToString());
        if (--_traceTicksLeft > 0)
        {
            _traceLine.Clear();
            return;
        }

        Server.PrintToConsole("[VIP Bhop] trace (U=usercmds S=simulate P=setupmove M=movement T=postthink, *=VIP, +/-=autobhop at entry):");
        for (var i = 1; i < _trace.Count; i++)
            Server.PrintToConsole($"[VIP Bhop] tick {i}: {_trace[i]}");
        StopTrace();
    }

    private void StopTrace()
    {
        if (_traceLine == null) return;
        _plugin.RemoveListener<Listeners.OnServerPreEntityThink>(OnPreEntityThink);
        _traceLine = null;
        _traceTicksLeft = 0;
        _trace.Clear();
        if (_sample == null) _controllerSlots.Clear();
        _serviceSlots.Clear();
        _pawnSlots.Clear();
    }

    private void OnTraceCommand(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller != null && !AdminManager.PlayerHasPermissions(caller, "@css/root")) return;
        if (!_mapReady)
        {
            info.ReplyToCommand("[VIP Bhop] No active map");
            return;
        }

        if (_traceLine == null)
            _plugin.RegisterListener<Listeners.OnServerPreEntityThink>(OnPreEntityThink);
        _trace.Clear();
        _traceLine = new System.Text.StringBuilder();
        _traceTicksLeft = 4; // The first, partial tick is discarded.
        info.ReplyToCommand("[VIP Bhop] tracing 3 ticks, result goes to the server console");
    }

    private void OnStatusCommand(CCSPlayerController? caller, CommandInfo info)
    {
        if (caller != null && !AdminManager.PlayerHasPermissions(caller, "@css/root")) return;
        if (info.ArgCount > 1 && info.GetArg(1).Equals("sample", StringComparison.OrdinalIgnoreCase))
        {
            if (!_mapReady)
                info.ReplyToCommand("[VIP Bhop] No active map");
            else if (_sampleRequested || _sample != null)
                info.ReplyToCommand("[VIP Bhop] A sample is already running");
            else
            {
                _sampleRequested = true;
                info.ReplyToCommand("[VIP Bhop] Sampling for 10 seconds of game time. Run css_vipbhop_status for results.");
            }
            return;
        }

        info.ReplyToCommand($"[VIP Bhop] {_plugin.ModuleVersion}, required hooks: {(IsWorking ? "OK" : "NOT INSTALLED")}, " +
            $"ProcessUsercmds: {(_processUsercmds != null ? "OK" : "NOT FOUND")}, PostThink: {(_postThink != null ? "OK" : "NOT FOUND")}");
        if (_mapReady && !_cvarAccessLost)
            info.ReplyToCommand($"[VIP Bhop] real values: {AutoBhopName}={_auto.Baseline} {EnableBhopName}={_enable.Baseline}, " +
                $"current: {_auto.Current}/{_enable.Current}, flags: {_autoBhop?.Flags}/{_enableBhop?.Flags}");

        if (_sampleRequested || _sample != null) info.ReplyToCommand("[VIP Bhop] Sample in progress");
        if (_lastSample is { } sample)
            info.ReplyToCommand(sample.Report());
        else
            info.ReplyToCommand("[VIP Bhop] No completed sample. Use css_vipbhop_status sample.");

        foreach (var player in Utilities.GetPlayers())
        {
            if (player is not { IsBot: false, IsHLTV: false } || (uint)player.Slot >= _states.Length) continue;
            var slot = player.Slot;
            var state = _states[slot];
            var simulated = _lastSample?.PlayerReport(slot, player.EntityHandle.Raw) ?? "n/a";
            info.ReplyToCommand($"[VIP Bhop] #{slot} {player.PlayerName}: enabled={state.Enabled} active={state.Active} " +
                $"sent={state.SentAutoBhop}/{state.SentEnableBhop} inMovementSet={state.ControllerAddress != IntPtr.Zero} " +
                $"inControllerSet={_activeControllers.ContainsKey(player.Handle)} simulate/tick={simulated}");
        }
    }

    private static void ClampSpeed(CCSPlayerController player, CCSPlayerPawn pawn, PlayerState state)
    {
        var grounded = ((PlayerFlags)pawn.Flags & PlayerFlags.FL_ONGROUND) != 0;
        var tookOff = state.WasGrounded && !grounded;
        state.WasGrounded = grounded;
        if (!tookOff || (player.Buttons & PlayerButtons.Jump) == 0) return;

        var velocity = pawn.AbsVelocity;
        var z = velocity.Z;
        if (!float.IsFinite(z) || z <= 0 ||
            !BhopSpeed.TryClamp(velocity.X, velocity.Y, state.MaxSpeed, out var x, out var y)) return;

        // Movement can reuse the landing speed when the engine processes its
        // next jump. Apply the cap after that jump, preserving vertical speed.
        if (float.IsFinite(x) && float.IsFinite(y))
            pawn.Teleport(velocity: new Vector3(x, y, z));
    }

    private HookResult OnRoundStart(EventRoundStart gameEvent, GameEventInfo info)
    {
        if (!_mapReady) return HookResult.Continue;
        _round++;
        _activations.Clear();
        RefreshPlayers();
        return HookResult.Continue;
    }

    private HookResult OnFreezeEnd(EventRoundFreezeEnd gameEvent, GameEventInfo info)
    {
        RefreshPlayers();
        return HookResult.Continue;
    }

    private void RefreshPlayers()
    {
        if (!_mapReady) return;
        var rules = GetGameRules();
        foreach (var player in Utilities.GetPlayers())
        {
            if (GetState(player) is { } state)
                RefreshPlayer(player, state, rules);
        }
    }

    private void ProcessActivations()
    {
        if (!_activations.HasPending) return;
        var now = Server.CurrentTime;
        if (!_activations.IsDue(now)) return;

        var rules = GetGameRules();
        try
        {
            for (var slot = 0; slot < _states.Length; slot++)
            {
                if (_activations.TryTakeDue(slot, now, out var activation))
                    Activate(slot, activation, rules, now);
            }
        }
        finally
        {
            _activations.UpdateDeadline();
        }
    }

    private void Activate(int slot, PendingBhopActivation activation, CCSGameRules? rules, float now)
    {
        var state = activation.State;
        if (!PlayerState.IsCurrent(_states[slot], state, _round, activation.Round, activation.Generation) ||
            Utilities.GetPlayerFromSlot(slot) is not { IsValid: true, Connected: PlayerConnectedState.Connected } player ||
            state.ControllerId != player.EntityHandle.Raw)
            return;

        RefreshPlayer(player, state, rules, now);
        if (state.Active) player.PrintToChat(GetTranslatedText("vip.Prefix") + " " + GetTranslatedText("bhop.Activated"));
    }

    private static CCSGameRules? GetGameRules()
    {
        return Utilities.FindAllEntitiesByDesignerName<CCSGameRulesProxy>("cs_gamerules")
            .FirstOrDefault(g => g.IsValid)?.GameRules;
    }

    private static void RestoreReplicationFlag(ConVar cvar, ConVarFlags originalFlags)
    {
        const ConVarFlags replicated = ConVarFlags.FCVAR_REPLICATED;
        cvar.Flags = (cvar.Flags & ~replicated) | (originalFlags & replicated);
    }

    public void Dispose()
    {
        if (_disposed) return;
        var wasReady = _mapReady;
        _mapReady = false;
        _disposed = true;
        _activations.Clear();
        StopTrace();
        _sampleRequested = false;
        _sample = null;
        _controllerSlots.Clear();
        _featureStateSet?.RemoveEventHandler(Api, (Action<CCSPlayerController, string, FeatureState>)OnFeatureStateSet);
        _availabilityChanged?.RemoveEventHandler(Api, (Action)RefreshPlayers);
        Api.OnPlayerSpawn -= OnPlayerSpawn;
        Api.PlayerLoaded -= OnPlayerLoaded;
        Api.PlayerRemoved -= OnPlayerRemoved;

        _postThink?.Unhook(PostThinkPre, HookMode.Pre);
        _processUsercmds?.Unhook(ProcessUsercmdsPre, HookMode.Pre);
        _simulateUserCommands?.Unhook(SimulateUserCommandsPre, HookMode.Pre);
        _setupMove?.Unhook(SetupMovePre, HookMode.Pre);
        _processMovement?.Unhook(ProcessMovementPre, HookMode.Pre);

        if (_autoBhopFlags is { } autoFlags) RestoreReplicationFlag(_autoBhop!, autoFlags);
        if (_enableBhopFlags is { } enableFlags) RestoreReplicationFlag(_enableBhop!, enableFlags);
        if (!wasReady) return;

        var pointersReady = TryRefreshTickCvarPointers();
        RestoreCvars();
        var auto = (pointersReady ? _auto.Current : _auto.Baseline) ? "true" : "false";
        var enable = (pointersReady ? _enable.Current : _enable.Baseline) ? "true" : "false";
        foreach (var player in Utilities.GetPlayers())
        {
            if (player is not { IsBot: false, IsHLTV: false }) continue;
            player.ReplicateConVar(AutoBhopName, auto);
            player.ReplicateConVar(EnableBhopName, enable);
        }
    }
}

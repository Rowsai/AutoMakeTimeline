using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Arrays;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace AutoMakeTimeline;

internal sealed class DevLibraLink : IDisposable
{
    private readonly IDalamudPluginInterface pi;
    private readonly IAddonLifecycle lifecycle;
    private readonly IFramework framework;
    private readonly ICallGateSubscriber<int> version;
    private readonly ICallGateSubscriber<uint, string> sample;
    private readonly BarrierPartyFrame frame = new();
    private BarrierCompatibility? reader;
    private IExposedPlugin? owner;
    private bool ipc;
    private volatile bool changed = true;
    private long nextCheck;
    private string state = "devLibraを確認中";
    private string lastRead = "";
    internal bool Available => !changed && (ipc || reader != null);
    internal string State => changed ? "devLibraを確認中" : state;
    internal string LastRead => changed ? "" : lastRead;

    internal DevLibraLink(IDalamudPluginInterface pi, IAddonLifecycle lifecycle, IFramework framework)
    {
        this.pi = pi;
        this.lifecycle = lifecycle;
        this.framework = framework;
        version = pi.GetIpcSubscriber<int>("devLibra.BarrierHP.Version");
        sample = pi.GetIpcSubscriber<uint, string>("devLibra.BarrierHP.SnapshotV1");
        pi.ActivePluginsChanged += Invalidate;
        lifecycle.RegisterListener(AddonEvent.PostUpdate, "_PartyList", PartyUpdated);
        lifecycle.RegisterListener(AddonEvent.PreFinalize, "_PartyList", PartyClosed);
    }

    private void Invalidate(IActivePluginsChangedEventArgs _) => changed = true;

    private bool HasIpc()
    {
        // A legacy service can disappear when its provider unloads.
        try { return version.HasFunction && sample.HasFunction && version.InvokeFunc() == 1; }
        catch { return false; }
    }
    internal void Clear()
    {
        frame.Clear();
        lastRead = "";
    }

    private void PartyClosed(AddonEvent _, AddonArgs args) => Clear();
    private unsafe void PartyUpdated(AddonEvent _, AddonArgs args)
    {
        if (changed || reader == null) return;
        frame.Clear();
        if (AtkStage.Instance() == null) return;
        var data = PartyListNumberArray.Instance();
        if (data == null) return;
        var replay = ContentsReplayManager.Instance();
        var playing = replay != null && (replay->PlaybackControls & ContentsReplayPlaybackControl.InPlayback) != 0;
        Span<PartyVitals> members = stackalloc PartyVitals[8];
        for (var i = 0; i < members.Length; ++i)
        {
            ref var m = ref data->PartyMembers[i];
            members[i] = new(m.EntityId, m.CurrentHealth, m.MaxHealth, m.ShieldsPercentage);
        }
        frame.Set(members, Environment.TickCount64, playing);
    }

    // Resolve on the framework thread, including after hot reload. Keep the
    // dedicated IPC v1 contract compatible with older, IPC-enabled editions.
    internal void Update()
    {
        var now = Environment.TickCount64;
        if (!changed && now < nextCheck) return;
        nextCheck = now + 2000;
        try
        {
            var hasIpc = HasIpc();
            if (!changed && ipc == hasIpc && (ipc || owner?.IsLoaded == true && reader != null)) return;
            changed = false;
            Clear();
            owner = null;
            reader = null;
            ipc = hasIpc;
            if (ipc) { state = "devLibra 接続済み / Barrier HP IPC v1"; return; }
            state = "devLibra 未接続（v1.0.0.4 以上を有効にしてください）";
            var active = pi.InstalledPlugins.FirstOrDefault(p => p.IsLoaded && p.InternalName == "devLibra");
            if (active == null) return;
            if (active.Version < BarrierCompatibility.Minimum)
            {
                state = $"devLibra v{active.Version} / 通常版は v1.0.0.4 以上が必要です";
                return;
            }
            state = $"devLibra v{active.Version} / Barrier HP の形式を確認できません";
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic || assembly.GetName().Name != "devLibra") continue;
                var plugin = pi.GetPlugin(assembly);
                if (plugin is not { IsLoaded: true, InternalName: "devLibra" } || active.Version != plugin.Version) continue;
                var compatible = BarrierCompatibility.Bind(assembly, plugin.Version);
                if (compatible == null) continue;
                owner = plugin;
                reader = compatible;
                state = $"devLibra v{plugin.Version} 接続済み / Barrier HP 直接参照";
                return;
            }
        }
        catch
        {
            reader = null;
            owner = null;
            ipc = false;
            state = "devLibra 接続確認に失敗しました。自動で再試行します";
        }
    }

    internal BarrierReading Read(uint entity, uint? maxHp, bool isReplay)
    {
        try
        {
            if (!Available) return new(null, State);
            BarrierReading result;
            if (ipc) result = BarrierWire.Read(sample.InvokeFunc(entity), entity, maxHp, Environment.TickCount64, isReplay);
            else
            {
                if (!framework.IsInFrameworkUpdateThread || reader == null || owner?.IsLoaded != true)
                {
                    lastRead = "devLibra / 更新待ち";
                    return new(null, lastRead);
                }
                var now = Environment.TickCount64;
                result = reader.Read(frame.Fresh(now, isReplay) ? reader.Snapshot() : null, frame, entity, maxHp, now, isReplay);
            }
            lastRead = result.Amount.HasValue ? $"受信成功  /  Barrier {result.Amount:N0}  /  {result.Source}" : result.Source;
            return result;
        }
        catch
        {
            if (ipc) changed = true;
            lastRead = "devLibra / Barrier HP の読み取りに失敗しました";
            return new(null, lastRead);
        }
    }

    public void Dispose()
    {
        pi.ActivePluginsChanged -= Invalidate;
        lifecycle.UnregisterListener(PartyUpdated, PartyClosed);
        reader = null;
        owner = null;
        Clear();
    }
}

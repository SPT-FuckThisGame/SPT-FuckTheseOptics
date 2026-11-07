using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Settings;
using EFT.Visual;
using UnityEngine;
using UnityEngine.Rendering;

namespace FuckTheseOptics;

// Debug / ProbeRender: a read-only, managed-only probe that verifies the assumptions behind the native hook that
// draws the first-person viewmodel with camera-relative object and view matrices (fixing float32 precision jitter far from the
// world origin). It never changes game state. Two parts, both written into the report (Debug / ReportKey, Debug / WriteReport):
//
//   A. Snapshot, built when the report is written, in raid with a MainPlayer and only while the setting is on:
//      the FPS camera's configuration and command buffers, every viewmodel renderer (hands: the set CameraManager.SetPlayer caches;
//      weapon: everything under the hands controller's item object) with its renderer flags and materials, and summary counts for the
//      questions the hook depends on: instancing, which passes exist (Deferred / ForwardBase / MotionVectors), transparency,
//      static batching and motion-vector modes.
//   B. Camera sequencing, recorded only while the setting is on: Camera.onPreCull / onPreRender / onPostRender append to a
//      preallocated ring (frame, event, camera instance id, microseconds). The report resolves camera names and prints the last three
//      frames, the FPS camera's preCull -> postRender duration and per-camera render counts, i.e. which cameras render in which order.
//
// The delegates exist only while the setting is on and are removed on Uninstall; an exception in a callback is logged once and
// latches the recording off. Nothing is logged per frame and the per-frame path does not allocate. Main thread only.
internal static class ViewmodelRenderProbe
{
    private const int Capacity = 256;
    private const int Mask = Capacity - 1;
    private const int MaxCameras = 32;
    private const byte PreCullEvent = 0;
    private const byte PreRenderEvent = 1;
    private const byte PostRenderEvent = 2;
    private static readonly string[] KindNames = { "preCull", "preRender", "postRender" };

    private struct Event
    {
        public int frame;
        public int camera;      // Object.GetInstanceID of the camera
        public byte kind;
        public long micros;     // Time.realtimeSinceStartupAsDouble in microseconds
    }

    private sealed class MaterialInfo
    {
        public Material material;
        public int id;
        public string shader;
        public int queue;
        public bool instancing;
        public int passCount;
        public int shaderPassCount;
        public string[] passNames;
        public string[] lightModes;
        public bool deferred, forwardBase, motionVectorsPass;
        public string keywords;
        public int slots;
    }

    private sealed class Summary
    {
        public int total, mesh, skinned, other;
        public int visible, forcedOff, staticBatched, skinnedMotionVectors;
        public readonly SortedDictionary<int, int> layers = new SortedDictionary<int, int>();
        public readonly Dictionary<string, int> shaders = new Dictionary<string, int>();
        public readonly Dictionary<string, int> motionModes = new Dictionary<string, int>();
    }

    private static readonly Event[] Ring = new Event[Capacity];
    private static readonly Camera.CameraCallback PreCullCallback = OnPreCull;
    private static readonly Camera.CameraCallback PreRenderCallback = OnPreRender;
    private static readonly Camera.CameraCallback PostRenderCallback = OnPostRender;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static ConfigEntry<bool> _setting;
    private static bool _failed;
    private static string _failure;
    private static int _head, _count;
    private static long _recorded;

    // Throws when the camera callbacks cannot be attached (Plugin.TryStart logs it); the probe stays off.
    internal static void Install()
    {
        if (_setting != null) return;
        _failed = false;
        _failure = null;
        _setting = Settings.ProbeRender;
        _setting.SettingChanged += OnSettingChanged;
        try
        {
            if (_setting.Value) Attach();
        }
        catch
        {
            Uninstall();
            throw;
        }
    }

    internal static void Uninstall()
    {
        if (_setting == null) return;
        _setting.SettingChanged -= OnSettingChanged;
        _setting = null;
        Detach();
    }

    private static void OnSettingChanged(object sender, EventArgs args)
    {
        try
        {
            if (_setting.Value) Attach();
            else Detach();
        }
        catch (Exception error)
        {
            Fail("attach", error);
        }
    }

    // Turning the setting on starts a fresh recording; the report only reads the ring while the setting is on.
    private static void Attach()
    {
        if (_failed) return;
        Detach();
        _head = _count = 0;
        _recorded = 0;
        Array.Clear(Ring, 0, Ring.Length);
        Camera.onPreCull += PreCullCallback;
        Camera.onPreRender += PreRenderCallback;
        Camera.onPostRender += PostRenderCallback;
    }

    private static void Detach()
    {
        Camera.onPreCull -= PreCullCallback;
        Camera.onPreRender -= PreRenderCallback;
        Camera.onPostRender -= PostRenderCallback;
    }

    private static void Fail(string where, Exception error)
    {
        if (_failed) return;
        _failed = true;
        _failure = where + ": " + error.Message;
        Plugin.Log?.LogWarning("Viewmodel render probe: " + where + " failed, recording disabled until restart (logged once): " + error);
        Detach();
    }

    private static void OnPreCull(Camera camera) => Record(PreCullEvent, camera);

    private static void OnPreRender(Camera camera) => Record(PreRenderEvent, camera);

    private static void OnPostRender(Camera camera) => Record(PostRenderEvent, camera);

    private static void Record(byte kind, Camera camera)
    {
        if (_failed) return;
        try
        {
            ref Event slot = ref Ring[_head];
            slot.frame = Time.frameCount;
            slot.camera = camera.GetInstanceID();
            slot.kind = kind;
            slot.micros = (long)(Time.realtimeSinceStartupAsDouble * 1000000.0);
            _head = (_head + 1) & Mask;
            if (_count < Capacity) _count++;
            _recorded++;
        }
        catch (Exception error)
        {
            Fail("Camera." + KindNames[kind], error);
        }
    }

    private static ref Event At(int index) => ref Ring[(_head - _count + index) & Mask];

    internal static void Write(StringBuilder sb)
    {
        if (_setting == null)
        {
            sb.AppendLine("Viewmodel render probe is not installed.");
            return;
        }

        if (_failed) sb.Append("DISABLED after failure: ").AppendLine(_failure);
        if (!_setting.Value)
        {
            sb.AppendLine("setting: off. Enable Debug / ProbeRender, play in raid for a few seconds, then write the report.");
            return;
        }

        sb.AppendLine("setting: on");
        sb.AppendLine("Read-only probe for a planned native camera-relative viewmodel draw hook (instancing, passes, motion vectors, camera order).");
        WriteSnapshot(sb);
        WriteSequence(sb);
    }

    // ---------------------------------------------------------------- A. snapshot

    private static void WriteSnapshot(StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("### A1. FPS camera");
        if (!CameraManager.Exist)
        {
            sb.AppendLine("CameraManager does not exist yet (not in raid?): camera and renderer snapshot skipped.");
            return;
        }

        Camera fps = CameraManager.Instance.Camera;
        if (fps == null) sb.AppendLine("CameraManager.Instance.Camera is null.");
        else WriteCamera(sb, fps);
        WriteAntiAliasing(sb);

        sb.AppendLine();
        sb.AppendLine("### A2. Viewmodel renderers");
        Player player = MainPlayer();
        if (player == null)
        {
            sb.AppendLine("no GameWorld.MainPlayer (not in raid?): renderer snapshot skipped.");
            return;
        }

        WriteRenderers(sb, player);
    }

    private static Player MainPlayer()
    {
        if (!Singleton<GameWorld>.Instantiated) return null;
        GameWorld world = Singleton<GameWorld>.Instance;
        return world == null ? null : world.MainPlayer;
    }

    private static void WriteCamera(StringBuilder sb, Camera camera)
    {
        sb.Append("camera: \"").Append(camera.name).Append("\" id=").Append(camera.GetInstanceID().ToString(Inv))
            .Append(" (CameraManager.Instance.Camera), == Camera.main: ").Append(camera == Camera.main ? "yes" : "no")
            .Append(", enabled=").Append(Flag(camera.enabled)).Append(", activeInHierarchy=").Append(Flag(camera.gameObject.activeInHierarchy)).AppendLine();
        sb.Append("actualRenderingPath=").Append(camera.actualRenderingPath)
            .Append(", depthTextureMode=").Append(camera.depthTextureMode)
            .Append(", allowHDR=").Append(Flag(camera.allowHDR))
            .Append(", allowMSAA=").Append(Flag(camera.allowMSAA))
            .Append(", opaqueSortMode=").Append(camera.opaqueSortMode)
            .Append(", depth=").Append(camera.depth.ToString("F1", Inv))
            .Append(", clearFlags=").Append(camera.clearFlags)
            .Append(", targetTexture=").Append(camera.targetTexture == null ? "none" : camera.targetTexture.name).AppendLine();
        sb.Append("cullingMask=0x").Append(camera.cullingMask.ToString("X8", Inv)).Append(" (").Append(LayerNames(camera.cullingMask)).Append(')').AppendLine();

        int total = 0;
        var lines = new StringBuilder();
        foreach (CameraEvent evt in Enum.GetValues(typeof(CameraEvent)))
        {
            CommandBuffer[] buffers = camera.GetCommandBuffers(evt);
            if (buffers.Length == 0) continue;
            total += buffers.Length;
            lines.Append("  ").Append(evt).Append(": ").Append(buffers.Length).Append(" [");
            for (int i = 0; i < buffers.Length; i++)
            {
                if (i > 0) lines.Append(", ");
                lines.Append(buffers[i].name);
            }

            lines.AppendLine("]");
        }

        sb.Append("command buffers: ").Append(total).Append(" (Camera.commandBufferCount=").Append(camera.commandBufferCount).Append(')');
        if (total == 0) sb.AppendLine(", none");
        else sb.AppendLine().Append(lines);
    }

    private static string LayerNames(int mask)
    {
        var names = new StringBuilder();
        for (int layer = 0; layer < 32; layer++)
        {
            if ((mask & (1 << layer)) == 0) continue;
            if (names.Length > 0) names.Append(", ");
            string name = LayerMask.LayerToName(layer);
            names.Append(string.IsNullOrEmpty(name) ? layer.ToString(Inv) : name);
        }

        return names.Length == 0 ? "none" : names.ToString();
    }

    // These are the configured EFT settings (what CameraManager.SetAntiAliasing was last applied from). The live PostProcessLayer and
    // SSAAImpl state is not read: they live in Unity.Postprocessing.Runtime, which this project does not reference. The camera's
    // depthTextureMode above already shows whether MotionVectors are requested.
    private static void WriteAntiAliasing(StringBuilder sb)
    {
        if (!Singleton<SettingsManager>.Instantiated)
        {
            sb.AppendLine("EFT graphics settings: SettingsManager is not instantiated.");
            return;
        }

        var graphics = Singleton<SettingsManager>.Instance.Graphics.Settings;
        sb.Append("EFT graphics settings: AntiAliasing=").Append(graphics.AntiAliasing.Value)
            .Append(", DLSSMode=").Append(graphics.DLSSMode.Value)
            .Append(", FSR2Mode=").Append(graphics.FSR2Mode.Value)
            .Append(", FSR3Mode=").Append(graphics.FSR3Mode.Value)
            .Append(", SuperSamplingFactor=").Append(graphics.SuperSamplingFactor.ToString("F2", Inv)).AppendLine();
    }

    private static void WriteRenderers(StringBuilder sb, Player player)
    {
        Transform root = player.Transform.Original;
        var seen = new HashSet<int>();
        var hands = new List<Renderer>();
        var weapon = new List<Renderer>();
        var materials = new Dictionary<int, MaterialInfo>();
        var order = new List<MaterialInfo>();
        var summary = new Summary();

        sb.AppendLine("legend: paths are relative to the MainPlayer transform; a leading '~' means the renderer is not under it (path from the scene root).");
        sb.AppendLine("  id=Object.GetInstanceID layer=n(name) en=Renderer.enabled act=activeInHierarchy vis=isVisible off=forceRenderingOff sb=isPartOfStaticBatch");
        sb.AppendLine("  shadow=shadowCastingMode rcv=receiveShadows mv=motionVectorGenerationMode lp=lightProbeUsage rp=reflectionProbeUsage anchor=probeAnchor");
        sb.AppendLine("  ord=sortingOrder prio=rendererPriority; mats=sharedMaterials by slot as name#instanceId (details in A3)");

        // Hands: the exact expression of CameraManager.SetPlayer.
        sb.AppendLine();
        sb.AppendLine("-- hands: Player.PlayerBody.BodySkins[EBodyModelPart.Hands].GetRenderers() (the set CameraManager.SetPlayer caches in handsRenderers)");
        PlayerBody body = player.PlayerBody;
        LoddedSkin handsSkin = null;
        if (body == null || body.BodySkins == null || !body.BodySkins.TryGetValue(EBodyModelPart.Hands, out handsSkin) || handsSkin == null)
            sb.AppendLine("no hands skin on the MainPlayer body.");
        else
        {
            foreach (Renderer renderer in handsSkin.GetRenderers())
            {
                if (renderer != null && seen.Add(renderer.GetInstanceID())) hands.Add(renderer);
            }

            CompareWithEftCache(sb, hands);
            foreach (Renderer renderer in hands) WriteRenderer(sb, renderer, root, 'H', materials, order, summary);
        }

        // Weapon: everything under the hands controller's item object (the WeaponPrefab root, mods and scopes are its children).
        sb.AppendLine();
        sb.AppendLine("-- weapon / held item: Player.HandsController.ControllerGameObject, GetComponentsInChildren<Renderer>(true)");
        Player.AbstractHandsController controller = player.HandsController;
        GameObject item = controller == null ? null : controller.ControllerGameObject;
        if (item == null) sb.AppendLine("no hands controller or no controller game object.");
        else
        {
            int duplicates = 0;
            foreach (Renderer renderer in item.GetComponentsInChildren<Renderer>(true))
            {
                if (renderer == null) continue;
                if (seen.Add(renderer.GetInstanceID())) weapon.Add(renderer);
                else duplicates++;
            }

            sb.Append("controller=").Append(controller.GetType().Name).Append(", item id=").Append(controller.Item == null ? "none" : controller.Item.Id)
                .Append(", object \"").Append(item.name).Append("\" at ").Append(PathOf(item.transform, root))
                .Append(", renderers: ").Append(weapon.Count).Append(duplicates > 0 ? " (+" + duplicates + " already listed under hands)" : string.Empty).AppendLine();
            WriteWeaponRelations(sb, player, controller, item.transform);
            foreach (Renderer renderer in weapon) WriteRenderer(sb, renderer, root, 'W', materials, order, summary);
        }

        sb.AppendLine();
        sb.AppendLine("### A3. Materials (distinct sharedMaterials of the renderers above)");
        sb.AppendLine("pass lines: index, Material.GetPassName, LightMode from Shader.FindPassTagValue(passIndex, \"LightMode\") ('?' = pass index beyond Shader.passCount, '-' = no tag)");
        WriteMaterials(sb, order);

        sb.AppendLine();
        sb.AppendLine("### A4. Summary");
        WriteSummary(sb, summary, order);
    }

    // Which transform contains the visible weapon model: relation of the item object to the animation transforms of the PWA.
    private static void WriteWeaponRelations(StringBuilder sb, Player player, Player.AbstractHandsController controller, Transform item)
    {
        var hands = player.ProceduralWeaponAnimation == null ? null : player.ProceduralWeaponAnimation.HandsContainer;
        sb.Append("item object vs transforms (inside = child of it, contains = it is a child of the item object): ");
        sb.Append("controller.WeaponRoot=").Append(Relation(item, controller.WeaponRoot));
        if (hands == null)
        {
            sb.AppendLine(", HandsContainer=null");
            return;
        }

        sb.Append(", HandsContainer.WeaponRoot=").Append(Relation(item, hands.WeaponRoot))
            .Append(", HandsContainer.WeaponRootAnim=").Append(Relation(item, hands.WeaponRootAnim))
            .Append(", HandsContainer.Weapon=").Append(Relation(item, hands.Weapon))
            .Append(", HandsContainer.Fireport=").Append(Relation(item, hands.Fireport)).AppendLine();
    }

    private static string Relation(Transform item, Transform other)
    {
        if (other == null) return "null";
        if (item == other) return "same";
        if (item.IsChildOf(other)) return "inside";
        if (other.IsChildOf(item)) return "contains";
        return "unrelated";
    }

    private static void CompareWithEftCache(StringBuilder sb, List<Renderer> hands)
    {
        Renderer[] cached = CameraManager.Instance.handsRenderers;
        if (cached == null)
        {
            sb.Append("renderers: ").Append(hands.Count).AppendLine(", CameraManager.handsRenderers is null.");
            return;
        }

        var cachedIds = new HashSet<int>();
        foreach (Renderer renderer in cached)
        {
            if (renderer != null) cachedIds.Add(renderer.GetInstanceID());
        }

        int missing = 0;
        foreach (Renderer renderer in hands)
        {
            if (!cachedIds.Remove(renderer.GetInstanceID())) missing++;
        }

        sb.Append("renderers: ").Append(hands.Count).Append(", CameraManager.handsRenderers: ").Append(cached.Length)
            .Append(missing == 0 && cachedIds.Count == 0 ? " (same set)" : " (DIFFERENT: " + missing + " not cached, " + cachedIds.Count + " cached but not listed)").AppendLine();
    }

    private static void WriteRenderer(StringBuilder sb, Renderer renderer, Transform root, char group, Dictionary<int, MaterialInfo> materials,
        List<MaterialInfo> order, Summary summary)
    {
        var skinned = renderer as SkinnedMeshRenderer;
        string kind = skinned != null ? "Skinned" : renderer is MeshRenderer ? "Mesh" : renderer.GetType().Name;
        int layer = renderer.gameObject.layer;
        string layerName = LayerMask.LayerToName(layer);
        Transform anchor = renderer.probeAnchor;

        sb.Append(' ').Append(group).Append(' ').Append(kind).Append(' ').Append(PathOf(renderer.transform, root))
            .Append(" id=").Append(renderer.GetInstanceID().ToString(Inv))
            .Append(" layer=").Append(layer).Append('(').Append(layerName).Append(')')
            .Append(" en=").Append(Flag(renderer.enabled))
            .Append(" act=").Append(Flag(renderer.gameObject.activeInHierarchy))
            .Append(" vis=").Append(Flag(renderer.isVisible))
            .Append(" off=").Append(Flag(renderer.forceRenderingOff))
            .Append(" sb=").Append(Flag(renderer.isPartOfStaticBatch))
            .Append(" shadow=").Append(renderer.shadowCastingMode)
            .Append(" rcv=").Append(Flag(renderer.receiveShadows))
            .Append(" mv=").Append(renderer.motionVectorGenerationMode)
            .Append(" lp=").Append(renderer.lightProbeUsage)
            .Append(" rp=").Append(renderer.reflectionProbeUsage)
            .Append(" anchor=").Append(anchor == null ? "none" : anchor.name)
            .Append(" ord=").Append(renderer.sortingOrder)
            .Append(" prio=").Append(renderer.rendererPriority).AppendLine();

        summary.total++;
        if (skinned != null) summary.skinned++;
        else if (renderer is MeshRenderer) summary.mesh++;
        else summary.other++;
        if (renderer.isVisible) summary.visible++;
        if (renderer.forceRenderingOff) summary.forcedOff++;
        if (renderer.isPartOfStaticBatch) summary.staticBatched++;
        Increment(summary.layers, layer);
        Increment(summary.motionModes, renderer.motionVectorGenerationMode.ToString());

        if (skinned != null)
        {
            if (skinned.skinnedMotionVectors) summary.skinnedMotionVectors++;
            Transform rootBone = skinned.rootBone;
            Mesh mesh = skinned.sharedMesh;
            sb.Append("     skinned: quality=").Append(skinned.quality)
                .Append(" updateWhenOffscreen=").Append(Flag(skinned.updateWhenOffscreen))
                .Append(" rootBone=").Append(rootBone == null ? "none" : rootBone.name)
                .Append(" sharedMesh=").Append(mesh == null ? "none" : mesh.vertexCount.ToString(Inv) + " vertices")
                .Append(" skinnedMotionVectors=").Append(Flag(skinned.skinnedMotionVectors)).AppendLine();
        }

        Material[] shared = renderer.sharedMaterials;
        sb.Append("     mats:");
        for (int slot = 0; slot < shared.Length; slot++)
        {
            Material material = shared[slot];
            if (material == null)
            {
                sb.Append(' ').Append(slot).Append("=null");
                continue;
            }

            MaterialInfo info = InfoOf(material, materials, order);
            info.slots++;
            Increment(summary.shaders, info.shader);
            sb.Append(' ').Append(slot).Append('=').Append(material.name).Append('#').Append(info.id.ToString(Inv));
        }

        sb.AppendLine();
    }

    private static MaterialInfo InfoOf(Material material, Dictionary<int, MaterialInfo> materials, List<MaterialInfo> order)
    {
        int id = material.GetInstanceID();
        if (materials.TryGetValue(id, out MaterialInfo known)) return known;

        Shader shader = material.shader;
        var info = new MaterialInfo
        {
            material = material,
            id = id,
            shader = shader == null ? "none" : shader.name,
            queue = material.renderQueue,
            instancing = material.enableInstancing,
            passCount = material.passCount,
            shaderPassCount = shader == null ? 0 : shader.passCount,
            keywords = string.Join(" ", material.shaderKeywords)
        };
        info.passNames = new string[info.passCount];
        info.lightModes = new string[info.passCount];
        var lightMode = new ShaderTagId("LightMode");
        for (int pass = 0; pass < info.passCount; pass++)
        {
            info.passNames[pass] = material.GetPassName(pass);
            string mode = shader == null || pass >= info.shaderPassCount ? "?" : shader.FindPassTagValue(pass, lightMode).name;
            if (string.IsNullOrEmpty(mode)) mode = "-";
            info.lightModes[pass] = mode;
            // ShaderLab LightMode tags are case-insensitive; EFT's shaders use upper case (DEFERRED, FORWARDBASE).
            if (string.Equals(mode, "Deferred", StringComparison.OrdinalIgnoreCase)) info.deferred = true;
            else if (string.Equals(mode, "ForwardBase", StringComparison.OrdinalIgnoreCase)) info.forwardBase = true;
            else if (string.Equals(mode, "MotionVectors", StringComparison.OrdinalIgnoreCase)) info.motionVectorsPass = true;
        }

        materials.Add(id, info);
        order.Add(info);
        return info;
    }

    private static void WriteMaterials(StringBuilder sb, List<MaterialInfo> order)
    {
        foreach (MaterialInfo info in order)
        {
            sb.Append(" #").Append(info.id.ToString(Inv)).Append(" \"").Append(info.material.name).Append("\" shader=\"").Append(info.shader)
                .Append("\" renderQueue=").Append(info.queue)
                .Append(" enableInstancing=").Append(Flag(info.instancing))
                .Append(" passCount=").Append(info.passCount);
            if (info.shaderPassCount != info.passCount) sb.Append(" (Shader.passCount=").Append(info.shaderPassCount).Append(')');
            sb.Append(" slots=").Append(info.slots).AppendLine();
            for (int pass = 0; pass < info.passCount; pass++)
                sb.Append("     pass ").Append(pass).Append(" \"").Append(info.passNames[pass]).Append("\" LightMode=").Append(info.lightModes[pass]).AppendLine();
            sb.Append("     keywords: ").AppendLine(info.keywords.Length == 0 ? "none" : info.keywords);
        }
    }

    private static void WriteSummary(StringBuilder sb, Summary summary, List<MaterialInfo> order)
    {
        sb.Append("renderers total: ").Append(summary.total).Append(" (Mesh ").Append(summary.mesh).Append(", Skinned ").Append(summary.skinned)
            .Append(", other ").Append(summary.other).Append("), isVisible now: ").Append(summary.visible)
            .Append(", forceRenderingOff: ").Append(summary.forcedOff).AppendLine();
        sb.Append("by layer:");
        foreach (KeyValuePair<int, int> pair in summary.layers)
            sb.Append(' ').Append(pair.Key).Append('(').Append(LayerMask.LayerToName(pair.Key)).Append(")=").Append(pair.Value);
        sb.AppendLine();

        var shaders = new List<KeyValuePair<string, int>>(summary.shaders);
        shaders.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
        sb.AppendLine("by shader (material slots):");
        foreach (KeyValuePair<string, int> pair in shaders) sb.Append("  ").Append(pair.Value).Append("  ").AppendLine(pair.Key);

        int instancing = 0, deferred = 0, forwardOnly = 0, neither = 0, transparent = 0, motionPass = 0;
        int instancingSlots = 0, deferredSlots = 0, forwardOnlySlots = 0, neitherSlots = 0, transparentSlots = 0, motionPassSlots = 0, slots = 0;
        foreach (MaterialInfo info in order)
        {
            slots += info.slots;
            if (info.instancing) { instancing++; instancingSlots += info.slots; }
            if (info.deferred) { deferred++; deferredSlots += info.slots; }
            else if (info.forwardBase) { forwardOnly++; forwardOnlySlots += info.slots; }
            else { neither++; neitherSlots += info.slots; }
            if (info.queue >= 2500) { transparent++; transparentSlots += info.slots; }
            if (info.motionVectorsPass) { motionPass++; motionPassSlots += info.slots; }
        }

        sb.Append("materials: ").Append(order.Count).Append(" distinct, ").Append(slots).AppendLine(" slots; counts as distinct (slots):");
        SummaryLine(sb, "enableInstancing", instancing, instancingSlots);
        SummaryLine(sb, "with a Deferred pass", deferred, deferredSlots);
        SummaryLine(sb, "forward-only (ForwardBase pass, no Deferred pass)", forwardOnly, forwardOnlySlots);
        SummaryLine(sb, "neither a Deferred nor a ForwardBase pass", neither, neitherSlots);
        SummaryLine(sb, "transparent (renderQueue >= 2500; independent of the pass classes above)", transparent, transparentSlots);
        SummaryLine(sb, "with a MotionVectors LightMode pass", motionPass, motionPassSlots);
        sb.Append("static-batched renderers (isPartOfStaticBatch): ").Append(summary.staticBatched).AppendLine();
        sb.Append("motionVectorGenerationMode (Camera = camera motion only, Object = per-object, ForceNoMotion = none):");
        foreach (KeyValuePair<string, int> pair in summary.motionModes) sb.Append(' ').Append(pair.Key).Append('=').Append(pair.Value);
        sb.AppendLine();
        sb.Append("skinned renderers with skinnedMotionVectors: ").Append(summary.skinnedMotionVectors).Append(" of ").Append(summary.skinned).AppendLine();
    }

    private static void SummaryLine(StringBuilder sb, string label, int distinct, int slots)
    {
        sb.Append("  ").Append(label).Append(": ").Append(distinct).Append(" (").Append(slots).AppendLine(")");
    }

    private static void Increment<TKey>(IDictionary<TKey, int> map, TKey key)
    {
        map.TryGetValue(key, out int value);
        map[key] = value + 1;
    }

    private static string PathOf(Transform transform, Transform root)
    {
        var parts = new List<string>();
        bool underRoot = false;
        for (Transform current = transform; current != null; current = current.parent)
        {
            if (current == root)
            {
                underRoot = true;
                break;
            }

            parts.Add(current.name);
        }

        parts.Reverse();
        string path = string.Join("/", parts);
        if (!underRoot) return "~" + path;
        return path.Length == 0 ? "." : path;
    }

    private static string Flag(bool value) => value ? "1" : "0";

    // ---------------------------------------------------------------- B. camera sequencing

    private static void WriteSequence(StringBuilder sb)
    {
        sb.AppendLine();
        sb.AppendLine("### B. Camera sequencing (Camera.onPreCull / onPreRender / onPostRender)");
        if (_failed) sb.AppendLine("recording is latched off after a failure; the ring below holds what was recorded before it.");
        if (_count == 0)
        {
            sb.AppendLine("no events recorded yet. Play in raid for a few seconds with the setting on, then write the report.");
            return;
        }

        Camera[] cameras = UnityEngine.Object.FindObjectsOfType<Camera>();
        Array.Sort(cameras, (a, b) => a.depth.CompareTo(b.depth));
        int fpsId = CameraManager.Exist && CameraManager.Instance.Camera != null ? CameraManager.Instance.Camera.GetInstanceID() : 0;

        sb.Append("events in ring: ").Append(_count).Append(" of ").Append(Capacity).Append(" (").Append(_recorded).AppendLine(" recorded since the setting was turned on)");
        sb.AppendLine("cameras alive now, by depth (cameras render in ascending depth, ties in an unspecified order): name id depth enabled targetTexture cullingMask");
        foreach (Camera camera in cameras)
        {
            sb.Append("  ").Append(camera.name).Append(" id=").Append(camera.GetInstanceID().ToString(Inv))
                .Append(camera.GetInstanceID() == fpsId ? " [FPS]" : string.Empty)
                .Append(" depth=").Append(camera.depth.ToString("F1", Inv))
                .Append(" en=").Append(Flag(camera.enabled && camera.gameObject.activeInHierarchy))
                .Append(" rt=").Append(camera.targetTexture == null ? "screen" : camera.targetTexture.name)
                .Append(" mask=0x").Append(camera.cullingMask.ToString("X8", Inv)).AppendLine();
        }

        WriteLastFrames(sb, cameras, fpsId);
        WriteCameraCounts(sb, cameras, fpsId);
    }

    private static string NameOf(int id, Camera[] cameras, int fpsId)
    {
        string name = null;
        foreach (Camera camera in cameras)
        {
            if (camera.GetInstanceID() != id) continue;
            name = camera.name;
            break;
        }

        if (name == null) name = "camera#" + id.ToString(Inv) + " (destroyed)";
        return id == fpsId ? name + " [FPS]" : name;
    }

    private static int SlotOf(int[] ids, ref int used, int id)
    {
        for (int i = 0; i < used; i++)
        {
            if (ids[i] == id) return i;
        }

        if (used == ids.Length) return -1;
        ids[used] = id;
        return used++;
    }

    // The last three frames in the ring, every event with its offset from the frame's first event, and per-camera preCull -> postRender.
    private static void WriteLastFrames(StringBuilder sb, Camera[] cameras, int fpsId)
    {
        int frames = 0;
        int start = _count;
        int lastFrame = int.MinValue;
        for (int i = _count - 1; i >= 0; i--)
        {
            int frame = At(i).frame;
            if (frame != lastFrame)
            {
                if (++frames > 3) break;
                lastFrame = frame;
            }

            start = i;
        }

        sb.AppendLine();
        sb.AppendLine("last frames (time = ms since the frame's first recorded event; the report is written during Update, so the newest frame is the last fully rendered one):");
        var ids = new int[MaxCameras];
        var firstPreCull = new long[MaxCameras];
        var lastPostRender = new long[MaxCameras];
        int index = start;
        while (index < _count)
        {
            int frame = At(index).frame;
            long origin = At(index).micros;
            int used = 0;
            Array.Clear(ids, 0, ids.Length);
            for (int i = 0; i < MaxCameras; i++) firstPreCull[i] = lastPostRender[i] = -1;

            sb.Append("frame ").Append(frame.ToString(Inv)).AppendLine(":");
            while (index < _count && At(index).frame == frame)
            {
                ref Event entry = ref At(index);
                sb.Append("  +").Append(((entry.micros - origin) / 1000.0).ToString("F3", Inv).PadLeft(8)).Append("  ")
                    .Append(KindNames[entry.kind].PadRight(10)).Append(' ').AppendLine(NameOf(entry.camera, cameras, fpsId));
                int slot = SlotOf(ids, ref used, entry.camera);
                if (slot >= 0)
                {
                    if (entry.kind == PreCullEvent && firstPreCull[slot] < 0) firstPreCull[slot] = entry.micros;
                    else if (entry.kind == PostRenderEvent) lastPostRender[slot] = entry.micros;
                }

                index++;
            }

            sb.Append("  preCull -> postRender per camera:");
            for (int slot = 0; slot < used; slot++)
            {
                sb.Append(slot == 0 ? " " : "; ").Append(NameOf(ids[slot], cameras, fpsId)).Append(' ');
                if (firstPreCull[slot] < 0 || lastPostRender[slot] < firstPreCull[slot]) sb.Append("partial");
                else sb.Append(((lastPostRender[slot] - firstPreCull[slot]) / 1000.0).ToString("F3", Inv)).Append(" ms");
            }

            sb.AppendLine();
        }
    }

    // Over the whole ring: per camera, event totals, frames with a render, most renders in one frame, and for the FPS camera the
    // preCull -> postRender duration and its position in the per-frame camera order. The oldest frame is skipped when the ring wrapped.
    private static void WriteCameraCounts(StringBuilder sb, Camera[] cameras, int fpsId)
    {
        var ids = new int[MaxCameras];
        var events = new int[MaxCameras * 3];
        var framesRendered = new int[MaxCameras];
        var maxPerFrame = new int[MaxCameras];
        var perFrame = new int[MaxCameras];
        var firstPreCull = new long[MaxCameras];
        var lastPostRender = new long[MaxCameras];
        var firstSeen = new int[MaxCameras];
        int used = 0;
        int frameCount = 0;
        int fpsFrames = 0, rankMin = int.MaxValue, rankMax = -1, camerasMin = int.MaxValue, camerasMax = 0;
        long durationSum = 0, durationMin = long.MaxValue, durationMax = 0;
        int skipFrame = _count == Capacity ? At(0).frame : int.MinValue;
        int unnamed = 0;

        int index = 0;
        while (index < _count)
        {
            int frame = At(index).frame;
            bool skip = frame == skipFrame;
            Array.Clear(perFrame, 0, perFrame.Length);
            for (int i = 0; i < MaxCameras; i++) firstPreCull[i] = lastPostRender[i] = -1;
            int order = 0;
            for (int i = 0; i < MaxCameras; i++) firstSeen[i] = -1;
            while (index < _count && At(index).frame == frame)
            {
                ref Event entry = ref At(index++);
                if (skip) continue;
                int slot = SlotOf(ids, ref used, entry.camera);
                if (slot < 0)
                {
                    unnamed++;
                    continue;
                }

                events[slot * 3 + entry.kind]++;
                if (firstSeen[slot] < 0) firstSeen[slot] = order++;
                if (entry.kind == PreCullEvent && firstPreCull[slot] < 0) firstPreCull[slot] = entry.micros;
                else if (entry.kind == PostRenderEvent)
                {
                    lastPostRender[slot] = entry.micros;
                    perFrame[slot]++;
                }
            }

            if (skip) continue;
            frameCount++;
            for (int slot = 0; slot < used; slot++)
            {
                if (perFrame[slot] > 0) framesRendered[slot]++;
                if (perFrame[slot] > maxPerFrame[slot]) maxPerFrame[slot] = perFrame[slot];
            }

            for (int slot = 0; slot < used; slot++)
            {
                if (ids[slot] != fpsId || firstSeen[slot] < 0) continue;
                camerasMin = Math.Min(camerasMin, order);
                camerasMax = Math.Max(camerasMax, order);
                rankMin = Math.Min(rankMin, firstSeen[slot]);
                rankMax = Math.Max(rankMax, firstSeen[slot]);
                if (firstPreCull[slot] >= 0 && lastPostRender[slot] >= firstPreCull[slot])
                {
                    long duration = lastPostRender[slot] - firstPreCull[slot];
                    fpsFrames++;
                    durationSum += duration;
                    durationMin = Math.Min(durationMin, duration);
                    durationMax = Math.Max(durationMax, duration);
                }
            }
        }

        sb.AppendLine();
        sb.Append("per-camera counts over ").Append(frameCount).AppendLine(" complete frames in the ring (events: preCull/preRender/postRender; renders = postRender events):");
        sb.AppendLine("  camera                                   preCull preRender postRender  frames-with-render  max-renders-per-frame");
        for (int slot = 0; slot < used; slot++)
        {
            sb.Append("  ").Append(NameOf(ids[slot], cameras, fpsId).PadRight(40))
                .Append(events[slot * 3 + PreCullEvent].ToString(Inv).PadLeft(8))
                .Append(events[slot * 3 + PreRenderEvent].ToString(Inv).PadLeft(10))
                .Append(events[slot * 3 + PostRenderEvent].ToString(Inv).PadLeft(11))
                .Append(framesRendered[slot].ToString(Inv).PadLeft(20))
                .Append(maxPerFrame[slot].ToString(Inv).PadLeft(23)).AppendLine();
        }

        if (unnamed > 0) sb.Append("  (").Append(unnamed).Append(" events of more than ").Append(MaxCameras).AppendLine(" distinct cameras not counted)");
        if (fpsId == 0) sb.AppendLine("FPS camera: CameraManager has no camera.");
        else if (fpsFrames == 0) sb.AppendLine("FPS camera: no complete preCull -> postRender pair recorded.");
        else
            sb.Append("FPS camera preCull -> postRender over ").Append(fpsFrames).Append(" frames: mean ")
                .Append((durationSum / (double)fpsFrames / 1000.0).ToString("F3", Inv)).Append(" ms, min ").Append((durationMin / 1000.0).ToString("F3", Inv))
                .Append(" ms, max ").Append((durationMax / 1000.0).ToString("F3", Inv)).Append(" ms; position in the frame's camera order (0 = first): ")
                .Append(rankMin).Append("..").Append(rankMax).Append(" of ").Append(camerasMin == camerasMax ? camerasMax.ToString(Inv) : camerasMin + ".." + camerasMax)
                .AppendLine(" cameras");
    }
}

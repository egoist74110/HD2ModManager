using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2SourceModel;

namespace HD2SourceMigration.IasConversion;

public sealed record IasEquipmentPose(IasFitModel Character, Mat4 Equipment);
public enum IasGearMotion { Bind, Stand, Walk, Travel, Rifle }

public sealed partial class IasEquipmentSession
{
    private static readonly (string Group,string Name,string Slot,string Parent)[] Groups =
    [
        ("backpack","背包","backpack","chest"), ("primary","主武器","sling","spine2"),
        ("secondary","手枪","pistol","r_thigh"), ("support1","支援武器一","support_mg","chest"),
        ("support2","支援武器二","support","chest"), ("sample","样本容器","attach_samplepouch","spine1"),
        ("pda","PDA","attach_intelpad","spine1"), ("silo","发射井遥控器","attach_intelpad","spine1"),
        ("c4","引爆器","attach_intelpad","spine1"), ("melee","近战副武器","target_designator","spine1")
    ];
    private readonly SocketDescriptor descriptor;
    private readonly string game;
    private readonly GameAssetLookup lookup;
    private readonly GameDataUnitMeshReader reader;
    private readonly GameAssetLookup materialLookup;
    private readonly Dictionary<string,IasSocketFrame?> changes = [];
    private readonly Dictionary<string,(IasFitRig Rig,int Slot)> mounts = [];
    private readonly IasFitModel model;
    private IasModelEdit preview = new(0,0,0,[]);
    public void PreviewEdits(IasModelEdit edit) => preview = edit;
    private IasFitMotion? motion, travel;
    public IReadOnlyDictionary<string,IasSocketFrame?> Changes => changes;
    public IasGearItem[] Items { get; }
    public string[] PreservedSlots { get; }
    public IasAppearance[] Looks { get; }
    public IasFitModel Body { get; private set; }

    internal IasEquipmentSession(SocketDescriptor doc, IasFitModel model, IasAppearance[] looks, string game)
    {
        descriptor = doc;
        this.game = game;
        var packages = new GameDataPackageResolver(game);
        lookup = new(packages,new HashSet<ulong> { PatchUnitMeshReader.UnitTypeId });
        reader = new(packages);
        materialLookup = IasMaterialResolver.CreateLookup(packages);
        this.model = model;
        Looks = looks;
        Body = model;
        SelectLook(looks[0]);
        Items = Groups.Where(g => !doc.Protected.Contains(g.Slot) && doc.Mounts.Contains(g.Parent))
            .SelectMany(g => GearCatalog.Data.Items[g.Group].Select(item => item with { Category=g.Name, Slot=g.Slot })).ToArray();
        PreservedSlots = Groups.Where(g=>!Items.Any(item=>item.Slot==g.Slot)).DistinctBy(g=>g.Slot)
            .Select(g=>g.Name).ToArray();
        if (Items.Length == 0) throw new InvalidDataException("没有可以统一编辑的身体挂点。");
    }

    public void SelectLook(IasAppearance look)
    {
        var visible = model.Meshes.Where((m,i) => look.Units.Contains(m.UnitId) && !preview.Hidden.Contains(i))
            .Select(m=>!preview.HasBodyChanges && preview.Sculpt == null ? m : m with
            {
                Points = m.Points.Select((p,i)=>preview.Transform(p,m.ChestInfluence(i),m,out _)).ToArray()
            }).ToList();
        Body = IasFitModel.Create(look.Label, visible);
        mounts.Clear();
        var rigs = visible.Where(m => descriptor.Units.Contains(m.UnitId)).Select(m=>m.SkinData!.Rig).Distinct().ToArray();
        foreach (var name in descriptor.Mounts.Concat(["hips","r_knee"]).Distinct())
        {
            var candidates = rigs.Select(r => (Rig:r, Slot:r.Slot(name))).Where(x=>x.Slot>=0).ToArray();
            if (candidates.Length == 0) continue;
            var first = candidates[0];
            var reference = Values(first.Rig.Bind(first.Slot));
            if (candidates.All(c => Values(c.Rig.Bind(c.Slot)).Zip(reference).All(pair=>Math.Abs(pair.First-pair.Second)<.003)))
                mounts[name] = first;
        }
    }

    public async Task<IasFitModel> LoadPreviewAsync(IasGearItem item, CancellationToken ct)
    {
        var gear = await LoadAsync(item,ct).ConfigureAwait(false);
        return await IasStandardConverter.WithPreviewTexturesAsync(gear,[],materialLookup,ct).ConfigureAwait(false);
    }

    public Task<IasFitModel> LoadAsync(IasGearItem item, CancellationToken ct) =>
        IasStandardConverter.LoadEquipmentAsync(item, lookup, reader, ct);

    internal static Mat4 Matrix(double[] values) => values.Length == 12
        ? new(values[0],values[1],values[2],values[3],values[4],values[5],values[6],values[7],
              values[8],values[9],values[10],values[11],0,0,0,1)
        : throw new InvalidDataException("挂点矩阵长度无效。");

    internal static double[] Values(Mat4 m) =>
        [m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34];

    internal static Mat4 Translate(Vec3 v) => new(1,0,0,v.X,0,1,0,v.Y,0,0,1,v.Z,0,0,0,1);
    private Mat4 Bind(string name) => mounts.TryGetValue(name, out var m) ? m.Rig.Bind(m.Slot)
        : throw new InvalidDataException($"当前外观缺少唯一的 {name} 骨骼。");

    internal IasSocketFrame? Frame(string slot) => changes.TryGetValue(slot,out var f) ? f : descriptor.Frames.GetValueOrDefault(slot);
    private static string Parent(IasGearItem item, IasSocketFrame? frame) =>
        frame is { Parent:not "native" } ? frame.Parent : Groups.First(g=>g.Slot==item.Slot).Parent;

    private Mat4 Socket(IasGearItem item, IasSocketFrame? frame) => frame?.Pose is { } pose
        ? Bind(frame.Parent)*Matrix(pose) : Matrix(GearCatalog.Data.Stowed[item.Slot]);

    private static Mat4 Extra(IasGearItem item, IasSocketFrame? frame) =>
        frame?.Offsets.GetValueOrDefault(item.Id) is { } offset ? Matrix(offset) : Mat4.Identity;

    public Mat4 Placement(IasGearItem item)
    {
        var frame = Frame(item.Slot);
        return Socket(item,frame)*Extra(item,frame)*Matrix(item.Offset);
    }

    public string Origin(IasGearItem item) => Frame(item.Slot) switch
    {
        { } f when f.Offsets.ContainsKey(item.Id) => "单件偏移",
        { Pose:not null } => "角色挂点",
        _ => "游戏默认参考"
    };

    public void UndoSlot(IasGearItem item) => changes.Remove(item.Slot);

    public bool PrimaryFollowsBody => Frame("sling") is { Pose: not null, Driver: null };

    // IAS native rows multiply every weapon delta by the live sling. Driven rows
    // also reapply that animation. A static BODY row uses the same parent as Follow().
    private IasSocketFrame BodyMount(IasGearItem item, IasSocketFrame? frame)
    {
        var parent = Parent(item,frame);
        return FixedMount(frame,parent,Bind(parent),Socket(item,frame));
    }

    internal static IasSocketFrame FixedMount(IasSocketFrame? frame,string parent,Mat4 bind,Mat4 socket)
    {
        var pose = frame?.Pose ?? Values(bind.Inverse()*socket);
        return new(parent,pose,null,null,frame?.Offsets ?? []);
    }

    public void MountPrimaryOnBody(IasGearItem item)
    {
        if (item.Slot!="sling") throw new ArgumentException("请选择主武器。",nameof(item));
        changes[item.Slot] = BodyMount(item,Frame(item.Slot));
    }

    // Frames are replaced on edit. Keep the distinction between an untouched slot
    // and an explicit reset (a null entry) when stepping through manual changes.
    public Action CaptureSlot(IasGearItem item)
    {
        var edited=changes.TryGetValue(item.Slot,out var frame);
        return () =>
        {
            if(edited) changes[item.Slot]=frame;
            else changes.Remove(item.Slot);
        };
    }

    public void Reset(IasGearItem item, bool single)
    {
        var frame = Frame(item.Slot);
        if (frame == null) return;
        var offsets = new Dictionary<string,double[]>(frame.Offsets);
        if (single)
        {
            if (!offsets.Remove(item.Id)) return;
            changes[item.Slot] = frame.Parent == "native" && offsets.Count==0 ? null : frame with { Offsets=offsets };
        }
        else changes[item.Slot] = offsets.Count==0 ? null : new("native",null,null,null,offsets);
    }

    public void Place(IasGearItem item, Mat4 desired, bool single)
    {
        var frame = Frame(item.Slot);
        if (item.Slot=="sling") frame=BodyMount(item,frame);
        var offsets = frame == null ? new Dictionary<string,double[]>() : new(frame.Offsets);
        var joint = desired*Matrix(item.Offset).Inverse();
        if (single)
        {
            offsets[item.Id] = Values(Socket(item,frame).Inverse()*joint);
            changes[item.Slot] = frame == null ? new("native",null,null,null,offsets) : frame with { Offsets=offsets };
            return;
        }
        string parent = Parent(item,frame);
        var local = Bind(parent).Inverse()*joint*Extra(item,frame).Inverse();
        string? driver = frame?.Driver ?? (item.Slot=="support" ? item.Slot : null);
        double[]? motionOffset = null;
        if (driver != null)
        {
            var inverseDriver = frame?.Motion is { } old && frame.Pose != null
                ? Matrix(old)*Matrix(frame.Pose).Inverse() : Matrix(GearCatalog.Data.Drivers[driver]).Inverse();
            motionOffset = Values(inverseDriver*local);
        }
        changes[item.Slot] = new(parent,Values(local),driver,motionOffset,offsets);
    }

    public async Task LoadMotionAsync(IasGearMotion action, CancellationToken ct)
    {
        if (action == IasGearMotion.Travel)
            travel ??= await IasFitMotion.ReadTravelAsync(new GameDataPackageResolver(game),ct).ConfigureAwait(false);
        else if (action != IasGearMotion.Bind)
            motion ??= await IasFitMotion.ReadAsync(new GameDataPackageResolver(game),ct).ConfigureAwait(false);
    }

    private (IasFitMotion Clip,IasFitMotion.Action Action) Clip(IasGearMotion action) => action switch
    {
        IasGearMotion.Travel => (travel!,IasFitMotion.Action.Stand),
        IasGearMotion.Walk => (motion!,IasFitMotion.Action.Walk),
        IasGearMotion.Rifle => (motion!,IasFitMotion.Action.Rifle),
        _ => (motion!,IasFitMotion.Action.Stand)
    };

    public double Duration(IasGearMotion action)
    {
        var (clip,kind) = Clip(action);
        return action == IasGearMotion.Bind ? 0 : clip.Duration(kind);
    }

    public IasEquipmentPose Pose(IasGearItem item, Mat4 placement, IasGearMotion action, double phase, CancellationToken ct)
    {
        if (action == IasGearMotion.Bind) return new(Body,placement);
        var (clip,kind) = Clip(action);
        var sample = clip.Sample(kind,phase);
        var palettes = new Dictionary<IasFitRig,Mat4[]>();
        Mat4[] Palette(IasFitRig rig)
        {
            if (!palettes.TryGetValue(rig,out var p)) palettes[rig] = p = rig.Palette(sample,true);
            return p;
        }
        var parent = Parent(item,Frame(item.Slot));
        if (!mounts.TryGetValue(parent,out var m)) throw new InvalidDataException($"挂点父骨 {parent} 不可用。");
        return new(IasFitMotion.Skin(Body,Palette,ct),Palette(m.Rig)[m.Slot]*placement);
    }

    public Mat4 Follow(IasGearItem item, Mat4 placement, IasGearMotion action, double phase)
    {
        if (action==IasGearMotion.Bind) return placement;
        var parent=Parent(item,Frame(item.Slot));
        if (!mounts.TryGetValue(parent,out var mount)) throw new InvalidDataException($"挂点父骨 {parent} 不可用。");
        var (clip,kind)=Clip(action);
        return mount.Rig.Palette(clip.Sample(kind,phase),true)[mount.Slot]*placement;
    }
}

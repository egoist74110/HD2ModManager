"""Compatibility for the three verified IAS 1.x companion groups on IAS 2.0.0."""

from pathlib import PurePosixPath
from shutil import copyfileobj
import struct


def is_wendy_patch_override(previous, current):
    previous = PurePosixPath(previous)
    current = PurePosixPath(current)
    # These archives are already deployed as ordered layers by the original mod.
    return previous.parent == current.parent and (previous.name, current.name) in {
        ('1de000bcfe445daf.patch_0', '1de000bcfe445daf.patch_1'),
        ('3196ede0c925ba83.patch_0', '3196ede0c925ba83.patch_1'),
        ('3196ede0c925ba83.patch_1', '3196ede0c925ba83.patch_2'),
    }


def airi_preview_base(host, target):
    # The menu shows exactly one mesh on this head Unit and drives only that mesh's bank.
    # Banks can reuse transform indices because every pose is written from the selected private Unit.
    if host.key == '518852b536a151ef' and target in {
        '08132a4e08a73009', '4488a5f65832c84d', '96b9667310798ad1', 'f4a3b38185ef2fc5',
    }:
        return host.oldnodes
    return host.oldnodes + len(host.newnodes)


def milfy_preview_nodes(host, target, data, mesh, palette, real_indices, nodes):
    if (host.key, target) != ('d93884ea73aaae2b', '03c894482063b8a5'):
        return nodes
    from native_menu_host import u, put, hash32

    # The ten smallest symmetric terminal joints in the back, side and twin hair chains.
    tips = {
        50: ('Back_L.015', 49, 'Back_L.014'), 92: ('Back_R.015', 91, 'Back_R.014'),
        142: ('Side_L.003', 141, 'Side_L.002'), 175: ('Side_R.003', 174, 'Side_R.002'),
        161: ('Side_L.022', 160, 'Side_L.021'), 194: ('Side_R.022', 193, 'Side_R.021'),
        209: ('Twin_L.005', 208, 'Twin_L.004'), 233: ('Twin_R.005', 232, 'Twin_R.004'),
        221: ('Twin_L.017', 220, 'Twin_L.016'), 245: ('Twin_R.017', 244, 'Twin_R.016'),
    }
    graph = u(data, 52)
    count = u(data, graph)
    hashes = graph + 16 + count * 132
    hierarchy = graph + 16 + count * 128
    if host.oldnodes != 18 or count != 256 or len(nodes) != 246 or host.newnodes:
        return nodes
    anchors = {u(data, mesh + 44), u(data, mesh + 48)}
    proposed = {}
    for tip, (name, parent, parent_name) in tips.items():
        if (tip not in nodes or parent not in nodes or tip in anchors or
                u(data, hashes + tip * 4) != hash32(name.encode()) or
                u(data, hashes + parent * 4) != hash32(parent_name.encode()) or
                struct.unpack_from('<H', data, hierarchy + tip * 4 + 2)[0] != parent):
            return nodes
        proposed[tip] = real_indices.index(parent)

    # Vertex skin weights and the inverse bind table stay intact. The preview's
    # per-draw indirection now points to the parent's existing inverse bind slot.
    group_table = u(palette, 12)
    for group in range(u(palette, group_table)):
        offset, size = struct.unpack_from('<II', palette, group_table + 4 + 8 * group)
        for index in range(size):
            entry = group_table + offset + index * 4
            bone = real_indices[u(palette, entry)]
            if bone in proposed:
                put(palette, entry, proposed[bone])
    return [node for node in nodes if node not in proposed]


def configure_airi(converter):
    import export_appearance
    from archives import GROUP, _Manifest
    from profile_common import hash64

    original_select = converter['select_manifest_stems']
    original_metadata = converter['write_paired_metadata']
    original_manifest = export_appearance.update_manifest
    colors = []
    selected_branch = None
    texture_type = hash64(b'texture')
    material_type = hash64(b'material')
    material_archive = '9ba626afa44a3aa3'
    equipment_archives = {'804e40c3115e9650', '85d392768bf6a259'}

    def normalize_exported_options(options):
        normalized = []
        for option in options:
            value = {key: option[key[0].lower() + key[1:]]
                     for key in ('Name', 'Include', 'Exclude', 'Image') if key[0].lower() + key[1:] in option}
            value['SubOptions'] = normalize_exported_options(option.get('subOptions', []))
            normalized.append(value)
        return normalized

    def select(model):
        nonlocal selected_branch
        manifest = model._manager()
        if manifest is None:
            return original_select(model)
        # The manager's own exporter uses camelCase. The official worker's
        # archive reader only recognizes PascalCase selection fields.
        if 'Options' not in manifest.value and 'options' in manifest.value:
            model._manifest = manifest = _Manifest(manifest.path, {
                **manifest.value, 'Options': normalize_exported_options(manifest.value['options']),
            })
        choices = manifest.choices
        if len(choices) < 2:
            return original_select(model)
        patches = {key: match for key in model.names if (match := GROUP.fullmatch(PurePosixPath(key).name))}
        model_branches, base_branches, overlays = [], [], []
        for branch, title in choices.items():
            stems = [key for key, match in patches.items() if not match[3] and branch in manifest.activation(key)]
            archives = {patches[key][1] for key in stems}
            if archives == equipment_archives:
                model_branches.append(branch)
            elif archives == {material_archive} and len(stems) == 1:
                stem, = stems
                rows = export_appearance.table(model.read(stem))[1]
                if any(row[1] == material_type for row in rows):
                    base_branches.append((branch, {row[0] for row in rows if row[1] == texture_type}))
                else:
                    overlays.append((branch, title, stem, rows))
            else:
                raise ValueError('Airi 的作者选项结构已改变，无法安全迁移。')
        if len(model_branches) != 1 or len(base_branches) != 1:
            raise ValueError('Airi 必须包含一组 RS-89 模型和一组基础材质。')
        model_branch, = model_branches
        (base_branch, base_textures), = base_branches
        for branch, title, stem, rows in overlays:
            if not rows or any(row[1] != texture_type or row[0] not in base_textures for row in rows):
                raise ValueError('Airi 配色包含基础材质之外的部件，无法安全迁移。')
            colors.append((branch, title, stem))
        selected_branch = base_branch
        if model.selection is not None:
            available_colors = [base_branch, *(branch for branch, _, _ in colors)]
            requested = model.selection['branches']
            if model.selection['manifest'] != manifest.fingerprint or len(requested) != 1:
                raise ValueError('Airi 的配色选项已改变，请重新选择。')
            selected_branch = tuple(map(int, requested[0].split('.')))
            if selected_branch not in available_colors:
                raise ValueError('所选配色已不在 Airi 的模型包内。')
        model.selection = {'manifest': manifest.fingerprint,
                           'branches': ['.'.join(map(str, branch)) for branch in (model_branch, base_branch)]}
        return original_select(model)

    def write_metadata(output, model, plan, ident, name, thumbnail, stamp=None):
        original_metadata(output, model, plan, ident, name, thumbnail, stamp)
        occupied = [*output.namelist(), plan['core_stem']]
        slots = [int(match[2]) for member in occupied
                 if (match := GROUP.fullmatch(PurePosixPath(member).name)) and match[1] == material_archive]
        overlay_slot = max(slots) + 1
        for index, (_, _, stem) in enumerate(colors, 1):
            target = f'Colors/{index:02d}/{material_archive}.patch_{overlay_slot}'
            for suffix in ('', '.stream', '.gpu_resources'):
                if stem + suffix in model.names:
                    with model._open(stem + suffix) as source, output.open(target + suffix, 'w') as destination:
                        copyfileobj(source, destination, 1024 * 1024)

    def update_manifest(manifest, job):
        original_manifest(manifest, job)
        if colors:
            manifest['Hd2mmIasLegacyRole'] = 'e15613694193441e88898aba85ec4bef'
            options = [
                {'Name': '默认巫女红', 'Include': []},
                *[{'Name': title, 'Include': [f'Colors/{index:02d}']}
                  for index, (_, title, _) in enumerate(colors, 1)],
            ]
            # The manager activates the first sub-option on import.
            selected_index = next((index for index, (branch, _, _) in enumerate(colors, 1)
                                   if branch == selected_branch), 0)
            options.insert(0, options.pop(selected_index))
            manifest['Options'][0]['SubOptions'] = options

    converter['select_manifest_stems'] = select
    converter['write_paired_metadata'] = write_metadata
    export_appearance.update_manifest = update_manifest

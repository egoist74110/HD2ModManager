"""Account for AQ preview witnesses before committing the companion archive."""
from hd2_system import preview_transport as sdk


def _section_bytes(unit, mesh, section, targets):
    # Same eligibility as preview_transport.compile_preview. A partial palette
    # discards the entire witness. The index and vertex bytes are hashed only.
    if mesh.LodIndex < 0 or mesh.StreamIndex > 1:
        return 0
    stream = unit.StreamInfoArray[mesh.StreamIndex]
    if stream.IndexBuffer_Type not in (0, 1):
        return 0
    width = 2 if stream.IndexBuffer_Type == 0 else 4
    if (section.NumIndices < 24 or section.NumIndices * width > 512 * 1024
            or section.NumVertices * stream.VertexStride < 32):
        return 0
    info = unit.BoneInfoArray[mesh.LodIndex]
    remap = info.Remaps[section.MaterialIndex]
    if any(info.RealIndices[real] not in targets for real in remap):
        return 0
    return sdk.SPEC.size + sdk.BONE.size * len(remap)


def measure(rig, entries, rows):
    fixed = sdk.HEADER.size + sdk.REFERENCE.size
    units = []
    choices = {}
    for profile in rig["profiles"]:
        uid = int(profile["unit_id"], 16)
        row = rows[uid]
        unit = entries[uid].LoadedData
        targets = {b["palette_slot"] for b in profile["target_bones"]}
        sections = []
        for i, mesh in enumerate(unit.MeshInfoArray):
            for j, section in enumerate(mesh.Sections):
                size = _section_bytes(unit, mesh, section, targets)
                sections.append(dict(mesh=i, section=j, records=int(size > 0), bytes=size))
        choice = row.get("visibilityChoice")
        name = choice["name"] if choice else row.get("accessory") if row.get("accessoryEnabled") else None
        key = f"material-{choice['id']}" if choice else f"accessory-{row['partSlot']}" if name else None
        records = sum(s["records"] for s in sections)
        size = sum(s["bytes"] for s in sections)
        units.append(dict(unitId=profile["unit_id"], nativeId=row["nativeUnitIdHex"], slot=row["partSlot"],
                          choice=key, records=records, bytes=size, sections=sections))
        group = choices.setdefault(key, dict(id=key, name=name, records=0, bytes=0))
        group["records"] += records
        group["bytes"] += size
    return dict(records=sum(u["records"] for u in units), recordLimit=1024,
                bytes=fixed + sum(u["bytes"] for u in units), byteLimit=sdk.MAX_BYTES,
                fixedBytes=fixed, units=units, choices=list(choices.values()))


def over_limit(report):
    return report["records"] > report["recordLimit"] or report["bytes"] > report["byteLimit"]


def describe(report, domain):
    required = [c for c in report["choices"] if c["id"] is None]
    base = dict(report, records=sum(c["records"] for c in required),
                bytes=report["fixedBytes"] + sum(c["bytes"] for c in required))
    options = [f"{c['name']}（{c['records']} 条，{c['bytes']} 字节）"
               for c in report["choices"] if c["id"] and c["records"]]
    report["adjustable"] = not over_limit(base) and any(
        (c["id"] or "").startswith("material-") and c["records"] for c in report["choices"])
    action = ("仅必选部件就已超限，请精简源模型的网格段或骨调色板后重试。" if over_limit(base)
              else "请减少以下差分后重试：" + "、".join(options) + "。")
    region = "身体" if domain == "BODY" else "头盔"
    return (f"IAS {region}预览容量超限，几何记录 {report['records']}/{report['recordLimit']} 条，"
            f"含文件头 {report['bytes']}/{report['byteLimit']} 字节。{action}")


def compile_checked(plan, rig, entries, rig_name, rig_blob, rows, report):
    # A changed SDK remains authoritative. Never reject an accepted preview
    # based on the estimate, or replace unrelated SDK validation failures.
    try:
        estimate = measure(rig, entries, rows)
    except (AttributeError, TypeError, KeyError, IndexError, ValueError) as error:
        report.update(status="unavailable", reason=str(error))
        estimate = None
    try:
        preview = sdk.compile_preview(plan, rig, entries, rig_name, rig_blob)
    except ValueError as error:
        if (estimate and over_limit(estimate)
                and str(error) in ("预览几何规格超过 1024 项", "预览配套超过 16 MiB")):
            report.update(estimate, status="exceeded")
            report["error"] = describe(report, report["domain"])
        raise
    if estimate is not None:
        if preview is None:
            report.update(status="empty")
        elif (getattr(sdk.HEADER, "format", None) == "<8s6I64sQ" and len(preview[1]) == estimate["bytes"]
              and preview[1].startswith(b"HD2PRV1\0")
              and sdk.HEADER.unpack_from(preview[1])[5] == estimate["records"]):
            report.update(estimate, status="verified")
        else:
            report.update(status="unavailable", reason="SDK 预览输出与预检格式或用量不一致")
    return preview

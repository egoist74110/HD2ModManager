"""Adapt decimal binding IDs only when the SDK misreads them as hexadecimal."""
import inspect
import sys
from types import FunctionType


def compile_part_physics(sdk, plan, authoring, weights, rig, build):
    compile_pack = sdk.compile_physics_pack
    args = plan, authoring, weights, rig, build
    try:
        return compile_pack(*args)
    except sdk.PhysicsCompileError as error:
        if "没有对应 Rig Profile" not in str(error):
            raise
        try:
            parse = sdk._unit_number
            source = inspect.getsource(compile_pack)
            if source.count('_unit_number(identity["unit_id"], f"{part}.identities")') != 1:
                raise ValueError("无法确认身份解析位置")
            profiles = {int(row["unit_id"], 16) for row in rig["profiles"]}
            fixes = {}
            for row in sdk.published_unit_rows(plan):
                uid = row["unit_id"]
                text = str(uid)
                where = row["part_slot"] + ".identities"
                if uid not in profiles or len(text) != 16 or not text.isdecimal():
                    continue
                parsed = parse(text, where)
                if parsed == int(text, 16) and parsed not in profiles and parsed != uid:
                    fixes[text, where] = uid
            if not fixes or not any(f"Unit {text} " in str(error) for text, _ in fixes):
                raise ValueError("未确认十进制身份与骨架一一对应")
        except (AttributeError, KeyError, TypeError, ValueError, OSError) as reason:
            print(f"IAS 跳过物理身份适配：{reason}", file=sys.stderr)
            raise error from None

        def parse_identity(value, where):
            if (value, where) in fixes:
                return fixes[value, where]
            return parse(value, where)

        # Isolate the retry. Never change the installed SDK or its module globals.
        retry = FunctionType(compile_pack.__code__, dict(compile_pack.__globals__, _unit_number=parse_identity),
                             compile_pack.__name__, compile_pack.__defaults__, compile_pack.__closure__)
        retry.__kwdefaults__ = compile_pack.__kwdefaults__
        print(f"IAS 已按发布计划校正 {len(fixes)} 个十进制物理绑定 ID")
        return retry(*args)

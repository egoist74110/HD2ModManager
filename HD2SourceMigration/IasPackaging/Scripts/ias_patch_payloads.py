"""Translate the manager's payload order to the installed IAS patch writer."""


def encode(payloads):
    try:
        from archive_payloads import encode as legacy_encode
    except ModuleNotFoundError as error:
        if error.name != "archive_payloads":
            raise
    else:
        return legacy_encode(payloads)

    from patch_layout import pack_base
    main, stream, gpu = pack_base({(kind, unit): (toc, side, graphics)
                                  for (unit, kind), (toc, graphics, side) in payloads.items()})
    return main, gpu, stream


def decode(main, gpu, stream):
    try:
        from archive_payloads import decode as legacy_decode
    except ModuleNotFoundError as error:
        if error.name != "archive_payloads":
            raise
    else:
        return legacy_decode(main, gpu, stream)

    if not main:
        return {}
    from export_appearance import table

    def payload(data, offset, length):
        if not length:
            return b""
        if offset + length > len(data):
            raise ValueError("IAS patch payload outside archive")
        return bytes(data[offset:offset + length])

    _, rows = table(main)
    return {(row[0], row[1]): (payload(main, row[2], row[7]),
                              payload(gpu, row[4], row[9]), payload(stream, row[3], row[8]))
            for row in rows}


def check_worker():
    sample = {(1, 2): (b"toc", b"gpu", b"stream"), (3, 2): (b"empty", b"", b"")}
    try:
        roundtrip = decode(*encode(sample))
    except ImportError as error:
        raise ValueError(f"IAS Worker 的 Python 模块加载失败：{error}") from error
    except (ValueError, TypeError) as error:
        raise ValueError(f"当前 IAS Worker 的 patch 接口不兼容：{error}") from error
    if roundtrip != sample:
        raise ValueError("当前 IAS Worker 不能回读写出的 TOC、GPU 或 stream")

"""Verify opened IDA database header and RIP-relative operand integrity."""


def run(db):
    import ida_funcs
    import ida_nalt
    import ida_ua
    import idaapi
    import idautils

    image_base = int(PARAMS["imageBase"])
    image_end = int(PARAMS["imageEnd"])
    sample_limit = int(PARAMS.get("sampleLimit", 20))

    root_filename = ida_nalt.get_root_filename() or ""
    input_path = ida_nalt.get_input_file_path() or ""
    md5_raw = ida_nalt.retrieve_input_file_md5()
    input_md5 = md5_raw.hex() if md5_raw else ""
    actual_base = int(idaapi.get_imagebase())

    issues = []
    if not root_filename.strip() or not root_filename.isascii() or any(ord(c) < 0x20 for c in root_filename):
        issues.append(f"corrupted root filename: {root_filename!r}")
    if not input_path.strip():
        issues.append("empty input file path")
    if len(input_md5) != 32 or input_md5 == "0" * 32:
        issues.append(f"invalid input file MD5: {input_md5!r}")
    if actual_base != image_base:
        issues.append(f"imageBase mismatch: IDB has {hex(actual_base)}, PE expects {hex(image_base)}")

    seen_literals = 0
    checked = 0
    mismatches = []
    for ea, name in idautils.Names():
        if checked >= sample_limit:
            break
        if not name.startswith("StringLiteral_"):
            continue
        seen_literals += 1
        for xref in idautils.XrefsTo(ea, 0):
            src = int(xref.frm)
            if not (image_base <= src < image_end):
                continue
            if not ida_funcs.get_func(src):
                continue
            insn = ida_ua.insn_t()
            if ida_ua.decode_insn(insn, src) <= 0:
                continue
            op_addrs = []
            for op in insn.ops:
                if op.type in (ida_ua.o_mem, ida_ua.o_near, ida_ua.o_far):
                    op_addrs.append(int(op.addr))
                elif op.type == ida_ua.o_imm:
                    op_addrs.append(int(op.value))
            if not op_addrs:
                continue
            checked += 1
            if ea not in op_addrs:
                mismatches.append(
                    {
                        "src": hex(src),
                        "xref": hex(ea),
                        "ops": [hex(a) for a in op_addrs],
                        "name": name,
                    }
                )
            break

    if checked == 0 and seen_literals > 0:
        issues.append(f"found {seen_literals} StringLiteral_* symbol(s) but 0 decodable in-function xrefs")
    if mismatches:
        first = mismatches[0]
        issues.append(
            f"{len(mismatches)}/{checked} sampled StringLiteral operands diverge from xrefs "
            f"(e.g. {first['src']} xref={first['xref']} ({first['name']}) decoded={first['ops']})"
        )

    return {
        "ok": len(issues) == 0,
        "rootFilename": root_filename,
        "checked": checked,
        "issues": issues,
    }

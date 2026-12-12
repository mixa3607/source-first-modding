"""Auto-detect Il2CppDumper / Hex-Rays runtime helper symbols in GameAssembly.dll."""

import collections
import re


def run(db):
    import ida_funcs
    import ida_hexrays
    import ida_lines
    import idautils
    import idc

    image_base = int(PARAMS["imageBase"])
    image_end = int(PARAMS["imageEnd"])

    candidates = []
    for ea, name in idautils.Names():
        if "$$" not in name:
            continue
        f = ida_funcs.get_func(ea)
        if not f or f.start_ea != ea:
            continue
        sz = f.end_ea - f.start_ea
        if 250 <= sz <= 2500:
            candidates.append(ea)

    step = max(1, len(candidates) // 80)
    sample = candidates[::step][:80]

    meta_votes = collections.Counter()
    nullref_votes = collections.Counter()
    oob_votes = collections.Counter()
    gc_global_votes = collections.Counter()

    re_byte_guard = re.compile(r"^if\s*\(\s*(byte_[0-9A-Fa-f]+)\s*==\s*0\s*\)$")
    re_sub_call = re.compile(r"\b(sub_[0-9A-Fa-f]+)\s*\(")
    re_null_if = re.compile(r"^if\s*\(\s*(?:!\s*[A-Za-z_]\w*|\(?[^()]*==\s*(?:nullptr|0)\)?)\s*\)$")
    re_oob_if = re.compile(r"^if\s*\(.*(?:max_length|\+\s*24\b|\+\s*0x18\b).*\)$")
    re_zero_arg_sub = re.compile(r"^(sub_[0-9A-Fa-f]+)\s*\(\s*\)\s*;$")
    re_label = re.compile(r"^LABEL_\d+:$")
    re_gc_guard = re.compile(r"\b(dword_[0-9A-Fa-f]+)\b")
    re_gc_table = re.compile(r"\b(qword_[0-9A-Fa-f]+)\s*\[")

    def next_stmt(lines, start_idx):
        for j in range(start_idx, min(len(lines), start_idx + 4)):
            t = lines[j].strip()
            if not t or t == "{" or re_label.match(t):
                continue
            return t
        return ""

    def is_small_noreturn_helper(name):
        ea = idc.get_name_ea_simple(name)
        if ea == idc.BADADDR:
            return False
        f = ida_funcs.get_func(ea)
        if not f:
            return False
        return (f.end_ea - f.start_ea) <= 64 and bool(f.flags & ida_funcs.FUNC_NORET)

    for ea in sample:
        try:
            cf = ida_hexrays.decompile(ea)
        except Exception:
            continue
        if not cf:
            continue
        lines = [ida_lines.tag_remove(sl.line) for sl in cf.get_pseudocode()]

        for i, raw in enumerate(lines):
            trimmed = raw.strip()

            m = re_byte_guard.match(trimmed)
            if m:
                guard_var = m.group(1)
                window = "\n".join(lines[i : i + 25])
                if f"{guard_var} = 1;" in window:
                    for sub in set(re_sub_call.findall(window)):
                        meta_votes[sub] += 1
                continue

            if re_oob_if.match(trimmed):
                m3 = re_zero_arg_sub.match(next_stmt(lines, i + 1))
                if m3 and is_small_noreturn_helper(m3.group(1)):
                    oob_votes[m3.group(1)] += 1
                continue

            if re_null_if.match(trimmed) and "cctor_finished" not in trimmed:
                m2 = re_zero_arg_sub.match(next_stmt(lines, i + 1))
                if m2 and is_small_noreturn_helper(m2.group(1)):
                    nullref_votes[m2.group(1)] += 1

            if "_m_prefetchw(" in trimmed:
                ctx_before = "\n".join(lines[max(0, i - 6) : i + 1])
                ctx_after = "\n".join(lines[i : min(len(lines), i + 10)])
                if "_InterlockedCompareExchange64" in ctx_after:
                    for g in set(re_gc_table.findall(ctx_before)):
                        gc_global_votes[g] += 1
                    for prev_line in lines[max(0, i - 6) : i]:
                        pt = prev_line.strip()
                        if ("!= 0" in pt or "== 0" in pt) and ("if" in pt or "=" in pt):
                            for g in set(re_gc_guard.findall(pt)):
                                gc_global_votes[g] += 1

    def pick_top(counter, min_votes=2):
        if not counter:
            return None
        name, count = counter.most_common(1)[0]
        return name if count >= min_votes else None

    gc_addrs = set()
    for name, count in gc_global_votes.items():
        if count < 2:
            continue
        ea = idc.get_name_ea_simple(name)
        if ea != idc.BADADDR and image_base <= int(ea) < image_end:
            gc_addrs.add(int(ea))

    return {
        "metadataInit": pick_top(meta_votes),
        "nullReference": pick_top(nullref_votes),
        "indexOutOfRange": pick_top(oob_votes),
        "gcWriteBarrierGlobals": sorted(gc_addrs),
    }

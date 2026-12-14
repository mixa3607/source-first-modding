"""Auto-detect IL2CPP runtime helper symbols in GameAssembly.dll via Hex-Rays ctree AST."""

import collections


def _unwrap_casts(expr, ida_hexrays):
    while expr is not None and expr.op == ida_hexrays.cot_cast:
        expr = expr.x
    return expr


def _is_byte_zero_guard(expr, image_base, image_end, ida_hexrays):
    """Return global EA if expr tests `byte_global == 0` or `!byte_global`."""
    e = _unwrap_casts(expr, ida_hexrays)
    if e is None:
        return None
    if e.op == ida_hexrays.cot_lnot:
        x = _unwrap_casts(e.x, ida_hexrays)
        if x is not None and x.op == ida_hexrays.cot_obj and x.type is not None and x.type.get_size() == 1:
            ea = int(x.obj_ea)
            if image_base <= ea < image_end:
                return ea
    elif e.op == ida_hexrays.cot_eq:
        x = _unwrap_casts(e.x, ida_hexrays)
        y = _unwrap_casts(e.y, ida_hexrays)
        if x is not None and y is not None:
            for obj_side, num_side in ((x, y), (y, x)):
                if (
                    obj_side.op == ida_hexrays.cot_obj
                    and num_side.op == ida_hexrays.cot_num
                    and int(num_side.n._value) == 0
                    and obj_side.type is not None
                    and obj_side.type.get_size() == 1
                ):
                    ea = int(obj_side.obj_ea)
                    if image_base <= ea < image_end:
                        return ea
    return None


def _is_oob_cond(expr, ida_hexrays):
    """Return True if expr references an IL2CPP array length (offset 0x18 on *_array or raw +0x18 dword)."""
    found = False

    class V(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_FAST)

        def visit_expr(self, x):
            nonlocal found
            if x.op in (ida_hexrays.cot_memptr, ida_hexrays.cot_memref) and int(x.m) == 0x18:
                parent_t = x.x.type
                if x.op == ida_hexrays.cot_memptr and parent_t is not None and parent_t.is_ptr():
                    parent_t = parent_t.get_pointed_object()
                if parent_t is not None and "_array" in str(parent_t):
                    found = True
                    return 1
            elif x.op == ida_hexrays.cot_ptr and x.type is not None and x.type.get_size() == 4:
                addr = _unwrap_casts(x.x, ida_hexrays)
                if addr is not None and addr.op == ida_hexrays.cot_add:
                    for num_side in (addr.x, addr.y):
                        if num_side.op == ida_hexrays.cot_num and int(num_side.n._value) == 0x18:
                            found = True
                            return 1
            return 0

    V().apply_to(expr, None)
    return found


def _is_cctor_cond(expr, ida_hexrays):
    """Return True if expr checks a field on Il2CppClass (e.g. `_2.cctor_finished`)."""
    found = False

    class V(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_FAST)

        def visit_expr(self, x):
            nonlocal found
            if x.op in (ida_hexrays.cot_memptr, ida_hexrays.cot_memref):
                parent_t = x.x.type
                if x.op == ida_hexrays.cot_memptr and parent_t is not None and parent_t.is_ptr():
                    parent_t = parent_t.get_pointed_object()
                if parent_t is not None and "Il2CppClass" in str(parent_t):
                    found = True
                    return 1
            return 0

    V().apply_to(expr, None)
    return found


def _is_null_cond(expr, ida_hexrays):
    """Return True if expr is a pointer null check (`!ptr`, `ptr == 0`, or `||` chain thereof)."""
    e = _unwrap_casts(expr, ida_hexrays)
    if e is None:
        return False
    if e.op == ida_hexrays.cot_lor:
        return _is_null_cond(e.x, ida_hexrays) or _is_null_cond(e.y, ida_hexrays)
    if e.op == ida_hexrays.cot_lnot:
        x = _unwrap_casts(e.x, ida_hexrays)
        return x is not None and x.type is not None and x.type.is_ptr()
    if e.op == ida_hexrays.cot_eq:
        x = _unwrap_casts(e.x, ida_hexrays)
        y = _unwrap_casts(e.y, ida_hexrays)
        if x is not None and y is not None:
            for ptr_side, num_side in ((x, y), (y, x)):
                if (
                    num_side.op == ida_hexrays.cot_num
                    and int(num_side.n._value) == 0
                    and ptr_side.type is not None
                    and ptr_side.type.is_ptr()
                ):
                    return True
    return False


def _first_call_target(insn, label_map, ida_hexrays, depth=0):
    """Resolve the first direct call target reached from insn, following blocks and gotos."""
    if insn is None or depth > 3:
        return None
    if insn.op == ida_hexrays.cit_block:
        for sub in insn.cblock:
            return _first_call_target(sub, label_map, ida_hexrays, depth + 1)
        return None
    if insn.op == ida_hexrays.cit_goto:
        return _first_call_target(label_map.get(insn.cgoto.label_num), label_map, ida_hexrays, depth + 1)
    if insn.op == ida_hexrays.cit_expr:
        e = _unwrap_casts(insn.cexpr, ida_hexrays)
        if e is not None and e.op == ida_hexrays.cot_call and e.x.op == ida_hexrays.cot_obj:
            return int(e.x.obj_ea)
    return None


def _call_name(call_expr, ida_hexrays, idc):
    if call_expr.x.op == ida_hexrays.cot_helper:
        return call_expr.x.helper or ""
    if call_expr.x.op == ida_hexrays.cot_obj:
        return idc.get_name(int(call_expr.x.obj_ea)) or ""
    return ""


def _collect_expr_globals(expr, image_base, image_end, ida_hexrays):
    out = set()

    class V(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_FAST)

        def visit_expr(self, e):
            if e.op == ida_hexrays.cot_obj:
                ea = int(e.obj_ea)
                if image_base <= ea < image_end:
                    out.add(ea)
            return 0

    V().apply_to(expr, None)
    return out


def run(db):
    import ida_funcs
    import ida_hexrays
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
        if 250 <= (f.end_ea - f.start_ea) <= 2500:
            candidates.append(ea)

    step = max(1, len(candidates) // 80)
    sample = candidates[::step][:80]

    meta_votes = collections.Counter()
    nullref_votes = collections.Counter()
    oob_votes = collections.Counter()
    gc_global_votes = collections.Counter()
    gc_barriers_seen = 0

    def is_small_noreturn_runtime(ea):
        f = ida_funcs.get_func(ea)
        if not f or (f.end_ea - f.start_ea) > 64 or not (f.flags & ida_funcs.FUNC_NORET):
            return False
        name = idc.get_name(ea) or ""
        return bool(name) and "$$" not in name

    for ea in sample:
        try:
            cf = ida_hexrays.decompile(ea)
        except Exception:
            continue
        if not cf:
            continue

        label_map = {}

        class LabelPass(ida_hexrays.ctree_visitor_t):
            def __init__(self):
                super().__init__(ida_hexrays.CV_FAST)

            def visit_insn(self, insn):
                if insn.label_num >= 0:
                    label_map[insn.label_num] = insn
                return 0

        LabelPass().apply_to(cf.body, None)

        var_to_global = {}

        class VarPass(ida_hexrays.ctree_visitor_t):
            def __init__(self):
                super().__init__(ida_hexrays.CV_FAST)

            def visit_expr(self, e):
                if e.op == ida_hexrays.cot_asg and e.x.op == ida_hexrays.cot_var:
                    gs = _collect_expr_globals(e.y, image_base, image_end, ida_hexrays)
                    if len(gs) == 1:
                        var_to_global[int(e.x.v.idx)] = next(iter(gs))
                return 0

        VarPass().apply_to(cf.body, None)

        class DetectPass(ida_hexrays.ctree_visitor_t):
            def __init__(self):
                super().__init__(ida_hexrays.CV_FAST)

            def visit_insn(self, insn):
                nonlocal gc_barriers_seen
                if insn.op != ida_hexrays.cit_if:
                    return 0
                cif = insn.cif
                cond = cif.expr

                # 1. One-time metadata init: if (byte_XXX == 0) { sub(...); ... byte_XXX = 1; }
                guard_ea = _is_byte_zero_guard(cond, image_base, image_end, ida_hexrays)
                if guard_ea is not None:
                    sets_guard = False
                    called_helpers = set()

                    class MetaScan(ida_hexrays.ctree_visitor_t):
                        def __init__(self):
                            super().__init__(ida_hexrays.CV_FAST)

                        def visit_expr(self, e):
                            nonlocal sets_guard
                            if (
                                e.op == ida_hexrays.cot_asg
                                and e.x.op == ida_hexrays.cot_obj
                                and int(e.x.obj_ea) == guard_ea
                            ):
                                rhs = _unwrap_casts(e.y, ida_hexrays)
                                if rhs is not None and rhs.op == ida_hexrays.cot_num and int(rhs.n._value) == 1:
                                    sets_guard = True
                            elif e.op == ida_hexrays.cot_call and e.x.op == ida_hexrays.cot_obj:
                                callee_ea = int(e.x.obj_ea)
                                cname = idc.get_name(callee_ea) or ""
                                if cname and "$$" not in cname and not cname.startswith("j_il2cpp_"):
                                    called_helpers.add(callee_ea)
                            return 0

                    MetaScan().apply_to(cif.ithen, None)
                    if sets_guard:
                        for callee_ea in called_helpers:
                            meta_votes[callee_ea] += 1
                    return 0

                # 2. NullRef / OOB throw helpers reached directly or via goto from if-guard
                callee_ea = _first_call_target(cif.ithen, label_map, ida_hexrays)
                if callee_ea is not None and is_small_noreturn_runtime(callee_ea):
                    if _is_oob_cond(cond, ida_hexrays):
                        oob_votes[callee_ea] += 1
                    elif _is_null_cond(cond, ida_hexrays) and not _is_cctor_cond(cond, ida_hexrays):
                        nullref_votes[callee_ea] += 1

                # 3. Incremental GC write barrier: innermost if containing _m_prefetchw + _InterlockedCompareExchange64
                has_prefetch = False
                has_cas = False
                has_nested_if = False
                table_globals = set()

                class GcBodyScan(ida_hexrays.ctree_visitor_t):
                    def __init__(self):
                        super().__init__(ida_hexrays.CV_FAST)

                    def visit_insn(self, s):
                        nonlocal has_nested_if
                        if s.op == ida_hexrays.cit_if:
                            has_nested_if = True
                        return 0

                    def visit_expr(self, e):
                        nonlocal has_prefetch, has_cas
                        if e.op == ida_hexrays.cot_call:
                            cname = _call_name(e, ida_hexrays, idc)
                            if cname == "_m_prefetchw":
                                has_prefetch = True
                            elif "InterlockedCompareExchange64" in cname:
                                has_cas = True
                        elif e.op == ida_hexrays.cot_idx:
                            base = _unwrap_casts(e.x, ida_hexrays)
                            if base is not None and base.op == ida_hexrays.cot_obj:
                                gea = int(base.obj_ea)
                                if image_base <= gea < image_end:
                                    table_globals.add(gea)
                        return 0

                GcBodyScan().apply_to(cif.ithen, None)
                if has_prefetch and has_cas and not has_nested_if:
                    gc_barriers_seen += 1
                    for g in table_globals:
                        gc_global_votes[g] += 1

                    class GcCondScan(ida_hexrays.ctree_visitor_t):
                        def __init__(self):
                            super().__init__(ida_hexrays.CV_FAST)

                        def visit_expr(self, e):
                            if e.op == ida_hexrays.cot_obj:
                                gea = int(e.obj_ea)
                                if image_base <= gea < image_end:
                                    gc_global_votes[gea] += 1
                            elif e.op == ida_hexrays.cot_var and int(e.v.idx) in var_to_global:
                                gc_global_votes[var_to_global[int(e.v.idx)]] += 1
                            return 0

                    GcCondScan().apply_to(cond, None)
                return 0

        DetectPass().apply_to(cf.body, None)

    def pick_top(counter, min_votes=2):
        if not counter:
            return None
        ea, count = counter.most_common(1)[0]
        if count < min_votes:
            return None
        return idc.get_name(ea) or None

    gc_addrs = {ea for ea, count in gc_global_votes.items() if count >= 2 and image_base <= ea < image_end}

    return {
        "metadataInit": pick_top(meta_votes),
        "nullReference": pick_top(nullref_votes),
        "indexOutOfRange": pick_top(oob_votes),
        "gcWriteBarrierGlobals": sorted(gc_addrs),
        "gcWriteBarriersSeen": gc_barriers_seen,
    }

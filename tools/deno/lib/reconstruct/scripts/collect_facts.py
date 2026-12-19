"""Collect native method callees, string IDs, and Hex-Rays Ctree semantic facts."""

import math
import struct

PARTIAL_HELPERS = frozenset(
    {
        "__helper__:LODWORD",
        "__helper__:HIDWORD",
        "__helper__:LOWORD",
        "__helper__:HIWORD",
        "__helper__:LOBYTE",
        "__helper__:HIBYTE",
        "__helper__:SLODWORD",
        "__helper__:SHIDWORD",
        "__helper__:SLOWORD",
        "__helper__:SHIWORD",
        "__helper__:SLOBYTE",
        "__helper__:SHIBYTE",
    }
)
SIMD_MASKS_32 = frozenset({0x80000000, 0x7FFFFFFF, 0xFFFFFFFF, 0x00000000})
SIMD_MASKS_64 = frozenset({0x8000000000000000, 0x7FFFFFFFFFFFFFFF, 0xFFFFFFFFFFFFFFFF, 0})
RDATA_AUTO_PREFIXES = ("dword_", "qword_", "xmmword_", "flt_", "dbl_")


def clean_type_name(t):
    if t is None:
        return ""
    cur = t
    while hasattr(cur, "is_ptr") and cur.is_ptr():
        pointed = cur.get_pointed_object()
        if pointed is None:
            break
        cur = pointed
    if hasattr(cur, "get_type_name"):
        named = cur.get_type_name()
        if named:
            return str(named)
    s = str(cur).strip()
    for prefix in ("const ", "volatile ", "struct ", "class ", "union "):
        while s.startswith(prefix):
            s = s[len(prefix) :].strip()
    return s.rstrip("* ")


def pointed_type(t):
    if t is None:
        return None
    return t.get_pointed_object() if t.is_ptr() else None


def type_size(t):
    if t is None:
        return 0
    sz = t.get_size()
    return int(sz) if sz and 0 < sz < 0x100000 else 0


def is_object_like_type(tname):
    return (
        tname.endswith("_o")
        or tname.endswith("_Fields")
        or tname.endswith("_StaticFields")
        or tname.endswith("_array")
    )


def get_call_name(call_expr, ida_hexrays, idc):
    x = call_expr.x
    while x is not None and x.op == ida_hexrays.cot_cast:
        x = x.x
    if x is None:
        return None
    if x.op == ida_hexrays.cot_helper:
        return "__helper__:" + str(x.helper)
    if x.op == ida_hexrays.cot_obj:
        return idc.get_name(x.obj_ea) or hex(x.obj_ea)
    return None


def is_zero_rhs(expr, ida_hexrays):
    cur = expr
    while cur is not None and cur.op == ida_hexrays.cot_cast:
        cur = cur.x
    if cur is None:
        return False
    if cur.op == ida_hexrays.cot_num:
        return int(cur.n._value) == 0
    if cur.op == ida_hexrays.cot_fnum:
        try:
            return float(cur.fpc.fnum.float) == 0.0
        except Exception:
            return False
    return False


def is_type_changing_cast(dst_type, rhs_expr, ida_hexrays):
    if rhs_expr is None or rhs_expr.op != ida_hexrays.cot_cast:
        return False
    dst_name = clean_type_name(dst_type)
    src_name = clean_type_name(rhs_expr.x.type)
    if not (is_object_like_type(dst_name) and src_name and src_name != dst_name):
        return False
    if is_object_like_type(src_name) or src_name.endswith("_c") or "Il2Cpp" in src_name:
        return True
    return src_name in ("__int64", "unsigned __int64", "void", "char", "int")


def _signed_i64(val):
    nv = int(val)
    return nv - (1 << 64) if nv >= (1 << 63) else nv


def _collect_arg0_aliases(cfunc, arg0_idx, ida_hexrays):
    assign_counts = {}
    assign_rhs = {}
    tainted_vars = set()

    class AliasPass(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_FAST)

        def visit_expr(self, e):
            if e.op == ida_hexrays.cot_asg and e.x.op == ida_hexrays.cot_var:
                idx = int(e.x.v.idx)
                assign_counts[idx] = assign_counts.get(idx, 0) + 1
                assign_rhs[idx] = e.y
                if is_type_changing_cast(e.x.type, e.y, ida_hexrays):
                    tainted_vars.add(idx)
            return 0

    AliasPass().apply_to(cfunc.body, None)

    if arg0_idx >= 0 and assign_counts.get(arg0_idx, 0) > 0:
        tainted_vars.add(arg0_idx)

    arg0_aliases = {arg0_idx: 0} if arg0_idx >= 0 else {}

    def eval_alias(expr):
        if expr is None:
            return None
        op = expr.op
        if op == ida_hexrays.cot_var:
            return arg0_aliases.get(int(expr.v.idx))
        if op == ida_hexrays.cot_cast:
            return eval_alias(expr.x)
        if op == ida_hexrays.cot_add:
            if expr.y.op == ida_hexrays.cot_num:
                base = eval_alias(expr.x)
                if base is not None:
                    stride = type_size(pointed_type(expr.x.type))
                    return base + int(expr.y.n._value) * (stride if stride > 0 else 1)
            elif expr.x.op == ida_hexrays.cot_num:
                base = eval_alias(expr.y)
                if base is not None:
                    stride = type_size(pointed_type(expr.y.type))
                    return base + int(expr.x.n._value) * (stride if stride > 0 else 1)
        if op == ida_hexrays.cot_ref:
            sub = expr.x
            off = 0
            while sub is not None and sub.op == ida_hexrays.cot_memref:
                off += int(sub.m)
                sub = sub.x
            if sub is not None and sub.op == ida_hexrays.cot_memptr:
                base = eval_alias(sub.x)
                if base is not None:
                    return base + int(sub.m) + off
        return None

    for _ in range(3):
        changed = False
        for idx, rhs in assign_rhs.items():
            if idx in arg0_aliases or assign_counts.get(idx, 0) != 1:
                continue
            delta = eval_alias(rhs)
            if delta is not None:
                arg0_aliases[idx] = delta
                changed = True
        if not changed:
            break

    return arg0_aliases, tainted_vars


def _unwrap_var_idx(expr, ida_hexrays):
    cur = expr
    while cur is not None and cur.op in (ida_hexrays.cot_cast, ida_hexrays.cot_asg):
        cur = cur.x
    if cur is not None and cur.op == ida_hexrays.cot_var:
        return int(cur.v.idx)
    return None


def _resolve_lvalue_chain(e, arg0_aliases, arg0_type, ida_hexrays):
    off = 0
    cur = e
    while cur is not None and cur.op == ida_hexrays.cot_memref:
        off += int(cur.m)
        cur = cur.x
    if cur is None:
        return None
    if cur.op == ida_hexrays.cot_memptr:
        off += int(cur.m)
        base = cur.x
        pt = pointed_type(base.type)
        owner = clean_type_name(pt) if pt is not None else clean_type_name(base.type)
        return base, owner, off, False
    if cur.op == ida_hexrays.cot_ptr:
        res = _resolve_addr(cur.x, arg0_aliases, arg0_type, ida_hexrays)
        if res is None:
            return None
        return res[0], res[1], res[2] + off, res[3]
    return None


def _resolve_addr(addr, arg0_aliases, arg0_type, ida_hexrays):
    if addr is None:
        return None
    op = addr.op
    if op == ida_hexrays.cot_cast:
        return _resolve_addr(addr.x, arg0_aliases, arg0_type, ida_hexrays)
    if op == ida_hexrays.cot_ref:
        if addr.x.op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
            return _resolve_lvalue_chain(addr.x, arg0_aliases, arg0_type, ida_hexrays)
        return None
    if op == ida_hexrays.cot_add:
        if addr.y.op == ida_hexrays.cot_num:
            res = _resolve_addr(addr.x, arg0_aliases, arg0_type, ida_hexrays)
            if res is not None:
                stride = type_size(pointed_type(addr.x.type))
                return res[0], res[1], res[2] + _signed_i64(addr.y.n._value) * (stride if stride > 0 else 1), True
        elif addr.x.op == ida_hexrays.cot_num:
            res = _resolve_addr(addr.y, arg0_aliases, arg0_type, ida_hexrays)
            if res is not None:
                stride = type_size(pointed_type(addr.y.type))
                return res[0], res[1], res[2] + _signed_i64(addr.x.n._value) * (stride if stride > 0 else 1), True
        return None
    if op == ida_hexrays.cot_sub:
        if addr.y.op == ida_hexrays.cot_num:
            res = _resolve_addr(addr.x, arg0_aliases, arg0_type, ida_hexrays)
            if res is not None:
                stride = type_size(pointed_type(addr.x.type))
                return res[0], res[1], res[2] - _signed_i64(addr.y.n._value) * (stride if stride > 0 else 1), True
        return None
    if op == ida_hexrays.cot_var:
        var_idx = _unwrap_var_idx(addr, ida_hexrays)
        if var_idx is not None and var_idx in arg0_aliases:
            return addr, arg0_type, 0, True
        if addr.type is not None and addr.type.is_ptr():
            owner = clean_type_name(pointed_type(addr.type))
            if is_object_like_type(owner):
                return addr, owner, 0, True
        return None
    if op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
        if addr.type is not None and addr.type.is_ptr():
            owner = clean_type_name(pointed_type(addr.type))
            if is_object_like_type(owner):
                return addr, owner, 0, True
    return None


def _is_consumed_by_outer(visitor, e, ida_hexrays):
    p = visitor.parent_expr()
    if p is None:
        return False
    if p.op == ida_hexrays.cot_memref and p.x == e:
        return True
    if p.op == ida_hexrays.cot_ref and p.x == e:
        parents = visitor.parents
        cur = p
        for i in range(len(parents) - 2, -1, -1):
            anc = parents[i]
            if anc is None or not anc.is_expr():
                break
            aex = anc.cexpr
            if aex.op == ida_hexrays.cot_ptr and aex.x == cur:
                return True
            if aex.op in (ida_hexrays.cot_cast, ida_hexrays.cot_add, ida_hexrays.cot_sub):
                cur = aex
                continue
            break
    return False


def _classify_access(visitor, e, compound_asg, inc_dec, ida_hexrays, idc):
    p = visitor.parent_expr()
    cur = e
    if p is not None and p.op == ida_hexrays.cot_call:
        if get_call_name(p, ida_hexrays, idc) in PARTIAL_HELPERS:
            parents = visitor.parents
            if len(parents) >= 2:
                gp = parents[len(parents) - 2]
                if gp is not None and gp.is_expr():
                    cur = p
                    p = gp.cexpr
    if p is None:
        return "read", False
    if p.op == ida_hexrays.cot_asg:
        if p.x == cur:
            return "write", is_zero_rhs(p.y, ida_hexrays)
        return "read", False
    if p.op in compound_asg:
        return ("rw" if p.x == cur else "read"), False
    if p.op in inc_dec:
        return "rw", False
    if p.op == ida_hexrays.cot_ref and p.x == cur:
        return "ref", False
    return "read", False


def _is_gc_barrier_expr(expr, gc_write_barrier_globals, ida_hexrays, idc):
    if expr is None:
        return False
    op = expr.op
    if op == ida_hexrays.cot_obj and int(expr.obj_ea) in gc_write_barrier_globals:
        return True
    if op == ida_hexrays.cot_band and expr.y.op == ida_hexrays.cot_num:
        mv = int(expr.y.n._value)
        if mv == 0x1FFFFF:
            return True
        if (
            mv == 0x3F
            and expr.x.op == ida_hexrays.cot_ushr
            and expr.x.y.op == ida_hexrays.cot_num
            and int(expr.x.y.n._value) == 12
        ):
            return True
    if op == ida_hexrays.cot_ushr and expr.y.op == ida_hexrays.cot_num:
        sh = int(expr.y.n._value)
        if sh == 6 and _is_gc_barrier_expr(expr.x, gc_write_barrier_globals, ida_hexrays, idc):
            return True
        if sh == 12:
            x = expr.x
            while x is not None and x.op == ida_hexrays.cot_cast:
                x = x.x
            if x is not None and x.op == ida_hexrays.cot_ref:
                return True
    if op == ida_hexrays.cot_call:
        cname = get_call_name(expr, ida_hexrays, idc)
        if cname and ("InterlockedCompareExchange" in cname or "prefetchw" in cname or "wbarrier" in cname):
            return True
    return False


def _inside_gc_barrier(visitor, gc_write_barrier_globals, ida_hexrays, idc):
    for anc in visitor.parents:
        if anc is None or not anc.is_expr():
            continue
        aex = anc.cexpr
        if _is_gc_barrier_expr(aex, gc_write_barrier_globals, ida_hexrays, idc):
            return True
        if aex.op in (ida_hexrays.cot_idx, ida_hexrays.cot_add, ida_hexrays.cot_shl):
            if _is_gc_barrier_expr(aex.x, gc_write_barrier_globals, ida_hexrays, idc) or _is_gc_barrier_expr(
                aex.y, gc_write_barrier_globals, ida_hexrays, idc
            ):
                return True
    return False


def _extract_rdata_floats(e, image_base, image_end, ida_bytes, ida_segment, idc):
    oea = int(e.obj_ea)
    if not (image_base <= oea < image_end):
        return []
    seg = ida_segment.getseg(oea)
    if not seg or ida_segment.get_segm_name(seg) != ".rdata":
        return []
    oname = idc.get_name(oea) or ""
    if oname and not oname.startswith(RDATA_AUTO_PREFIXES):
        return []

    ts = str(e.type)
    sz = type_size(e.type)
    if ts == "float" or (sz == 4 and oname.startswith("flt_")):
        raw_b = ida_bytes.get_bytes(oea, 4)
        if raw_b and len(raw_b) == 4:
            bits = struct.unpack("<I", raw_b)[0]
            if bits not in SIMD_MASKS_32:
                val = struct.unpack("<f", raw_b)[0]
                if math.isfinite(val):
                    return [{"value": val, "bits": hex(bits), "nbytes": 4, "source": "rdata_f32"}]
        return []

    if ts == "double" or (sz == 8 and oname.startswith("dbl_")):
        raw_b = ida_bytes.get_bytes(oea, 8)
        if raw_b and len(raw_b) == 8:
            bits = struct.unpack("<Q", raw_b)[0]
            if bits not in SIMD_MASKS_64:
                val = struct.unpack("<d", raw_b)[0]
                if math.isfinite(val):
                    return [{"value": val, "bits": hex(bits), "nbytes": 8, "source": "rdata_f64"}]
        return []

    if sz == 16 and ("__m128" in ts or oname.startswith("xmmword_")):
        raw_b = ida_bytes.get_bytes(oea, 16)
        if not raw_b or len(raw_b) != 16:
            return []
        u32s = struct.unpack("<4I", raw_b)
        u64s = struct.unpack("<2Q", raw_b)
        if all(x in SIMD_MASKS_32 for x in u32s) or all(x in SIMD_MASKS_64 for x in u64s):
            return []
        found = []
        for lb in set(u32s):
            if lb in SIMD_MASKS_32:
                continue
            exp = (lb >> 23) & 0xFF
            if 100 <= exp <= 155:
                val = struct.unpack("<f", struct.pack("<I", lb))[0]
                if math.isfinite(val):
                    found.append({"value": val, "bits": hex(lb), "nbytes": 4, "source": "rdata_xmm"})
        return found

    return []


def _extract_fnum_const(e, parent_expr, ida_hexrays):
    try:
        val = float(e.fpc.fnum.float)
        nb = int(e.fpc.nbytes)
    except Exception:
        return None
    if parent_expr is not None and parent_expr.op == ida_hexrays.cot_fneg:
        val = -val
    if not math.isfinite(val):
        return None
    if nb == 4:
        bits = struct.unpack("<I", struct.pack("<f", val))[0]
        val_r = struct.unpack("<f", struct.pack("<I", bits))[0]
    else:
        nb = 8
        bits = struct.unpack("<Q", struct.pack("<d", val))[0]
        val_r = val
    return {"value": val_r, "bits": hex(bits), "nbytes": nb, "source": "fnum"}


def _dedup_field_accesses(field_accesses):
    seen = set()
    out = []
    for fa in field_accesses:
        key = (
            fa["ownerType"],
            fa["isArg0"],
            fa["isStatic"],
            fa["offset"],
            fa["size"],
            fa["kind"],
            fa["raw"],
            fa["tainted"],
            fa["isZeroWrite"],
        )
        if key not in seen:
            seen.add(key)
            out.append(fa)
    return out


def _dedup_float_constants(float_constants):
    seen = set()
    out = []
    for fc in float_constants:
        key = (fc["bits"], fc["nbytes"], fc["source"])
        if key not in seen:
            seen.add(key)
            out.append(fc)
    return out


def _count_catches(cfunc, ida_hexrays, idc):
    """Count IL2CPP catch handlers via Hex-Rays cit_try/cit_catch Ctree AST nodes."""
    cit_try = getattr(ida_hexrays, "cit_try", None)
    if cit_try is None:
        return 0
    catch_count = 0

    class CatchFinder(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_FAST)

        def visit_insn(self, insn):
            nonlocal catch_count
            if insn.op == cit_try and getattr(insn, "ctry", None) is not None:
                for catch in getattr(insn.ctry, "catch", None) or ():
                    found = False

                    class CallChecker(ida_hexrays.ctree_visitor_t):
                        def __init__(self):
                            super().__init__(ida_hexrays.CV_FAST)

                        def visit_expr(self, expr):
                            nonlocal found
                            if expr.op == ida_hexrays.cot_call and get_call_name(expr, ida_hexrays, idc) == "il2cpp_class_is_assignable_from":
                                found = True
                                return 1
                            return 0

                    body = getattr(catch, "body", None)
                    if body is not None:
                        CallChecker().apply_to(body, None)
                    if found:
                        catch_count += 1
            return 0

    CatchFinder().apply_to(cfunc.body, None)
    return catch_count


def _extract_ctree(ea, ctx):
    ida_hexrays = ctx["ida_hexrays"]
    ida_bytes = ctx["ida_bytes"]
    ida_lines = ctx["ida_lines"]
    ida_segment = ctx["ida_segment"]
    idc = ctx["idc"]
    image_base = ctx["image_base"]
    image_end = ctx["image_end"]
    gc_write_barrier_globals = ctx["gc_write_barrier_globals"]
    compound_asg = ctx["compound_asg"]
    inc_dec = ctx["inc_dec"]

    try:
        cfunc = ida_hexrays.decompile(ea)
    except Exception as exc:
        return "", [], [], 0, f"decompile({hex(ea)}) raised {type(exc).__name__}: {exc}"
    if cfunc is None:
        return "", [], [], 0, f"decompile({hex(ea)}) returned None"

    lvars = list(cfunc.lvars)
    arg0_idx = int(cfunc.argidx[0]) if len(cfunc.argidx) > 0 else -1
    arg0_type = clean_type_name(lvars[arg0_idx].type()) if 0 <= arg0_idx < len(lvars) else ""
    arg0_aliases, tainted_vars = _collect_arg0_aliases(cfunc, arg0_idx, ida_hexrays)

    field_accesses = []
    float_constants = []

    def record_field_access(visitor, e, res, size_override=None):
        base, owner, off, is_raw = res
        var_idx = _unwrap_var_idx(base, ida_hexrays)
        is_a0 = var_idx is not None and var_idx in arg0_aliases
        if is_a0:
            off += arg0_aliases[var_idx]
            if not owner or not is_object_like_type(owner):
                owner = arg0_type
        if not (is_a0 or is_object_like_type(owner)):
            return
        kind, is_zero = _classify_access(visitor, e, compound_asg, inc_dec, ida_hexrays, idc)
        field_accesses.append(
            {
                "ownerType": owner,
                "isArg0": is_a0,
                "isStatic": owner.endswith("_StaticFields"),
                "offset": off,
                "size": size_override if size_override is not None else type_size(e.type),
                "kind": kind,
                "raw": is_raw,
                "tainted": var_idx is not None and var_idx in tainted_vars,
                "isZeroWrite": is_zero,
            }
        )

    class FactVisitor(ida_hexrays.ctree_visitor_t):
        def __init__(self):
            super().__init__(ida_hexrays.CV_PARENTS)

        def visit_expr(self, e):
            if _inside_gc_barrier(self, gc_write_barrier_globals, ida_hexrays, idc):
                return 0
            op = e.op
            if op in (ida_hexrays.cot_memref, ida_hexrays.cot_memptr):
                if not _is_consumed_by_outer(self, e, ida_hexrays):
                    res = _resolve_lvalue_chain(e, arg0_aliases, arg0_type, ida_hexrays)
                    if res is not None:
                        record_field_access(self, e, res)
            elif op == ida_hexrays.cot_ptr:
                res = _resolve_addr(e.x, arg0_aliases, arg0_type, ida_hexrays)
                if res is not None:
                    sz = int(e.ptrsize) if e.ptrsize and e.ptrsize > 0 else type_size(e.type)
                    record_field_access(self, e, res, size_override=sz)
            elif op == ida_hexrays.cot_fnum:
                fc = _extract_fnum_const(e, self.parent_expr(), ida_hexrays)
                if fc is not None:
                    float_constants.append(fc)
            elif op == ida_hexrays.cot_obj:
                float_constants.extend(
                    _extract_rdata_floats(e, image_base, image_end, ida_bytes, ida_segment, idc)
                )
            return 0

    FactVisitor().apply_to(cfunc.body, None)

    ctree_error = None
    try:
        catch_count = _count_catches(cfunc, ida_hexrays, idc)
    except Exception as exc:
        catch_count = 0
        ctree_error = f"catch scan failed for {hex(ea)}: {type(exc).__name__}: {exc}"

    return (
        arg0_type,
        _dedup_field_accesses(field_accesses),
        _dedup_float_constants(float_constants),
        catch_count,
        ctree_error,
    )


def run(db):
    import ida_bytes
    import ida_funcs
    import ida_hexrays
    import ida_lines
    import ida_segment
    import idc
    from ida_domain.base import InvalidEAError

    image_base = int(PARAMS["imageBase"])
    image_end = int(PARAMS["imageEnd"])
    addresses = [int(a) for a in PARAMS["addresses"]]
    gc_write_barrier_globals = {int(g) for g in PARAMS["gcWriteBarrierGlobals"]}

    ctx = {
        "ida_bytes": ida_bytes,
        "ida_hexrays": ida_hexrays,
        "ida_lines": ida_lines,
        "ida_segment": ida_segment,
        "idc": idc,
        "image_base": image_base,
        "image_end": image_end,
        "gc_write_barrier_globals": gc_write_barrier_globals,
        "compound_asg": {
            ida_hexrays.cot_asgbor,
            ida_hexrays.cot_asgxor,
            ida_hexrays.cot_asgband,
            ida_hexrays.cot_asgadd,
            ida_hexrays.cot_asgsub,
            ida_hexrays.cot_asgmul,
            ida_hexrays.cot_asgsshr,
            ida_hexrays.cot_asgushr,
            ida_hexrays.cot_asgshl,
            ida_hexrays.cot_asgsdiv,
            ida_hexrays.cot_asgudiv,
            ida_hexrays.cot_asgsmod,
            ida_hexrays.cot_asgumod,
        },
        "inc_dec": {
            ida_hexrays.cot_preinc,
            ida_hexrays.cot_postinc,
            ida_hexrays.cot_predec,
            ida_hexrays.cot_postdec,
        },
    }

    def name_at(target):
        if not image_base <= target < image_end:
            return None
        try:
            return db.names.get_at(target)
        except InvalidEAError:
            return None

    methods = []
    for ea in addresses:
        func = db.functions.get_at(ea)
        if not func and ida_funcs.add_func(ea):
            func = db.functions.get_at(ea)
        if not func:
            methods.append(
                {
                    "address": ea,
                    "name": name_at(ea) or hex(ea),
                    "size": 0,
                    "callees": [],
                    "stringIds": [],
                    "arg0Type": "",
                    "fieldAccesses": [],
                    "floatConstants": [],
                    "catchCount": 0,
                    "missing": True,
                }
            )
            continue

        callees = set()
        string_ids = set()
        for insn in db.functions.get_instructions(func):
            targets = list(db.xrefs.calls_from_ea(insn.ea))
            targets += [j for j in db.xrefs.jumps_from_ea(insn.ea) if not func.start_ea <= j < func.end_ea]
            for target in targets:
                name = name_at(target)
                if name:
                    callees.add(name)
            for target in db.xrefs.data_refs_from_ea(insn.ea):
                name = name_at(target)
                if name and name.startswith("StringLiteral_"):
                    suffix = name.removeprefix("StringLiteral_")
                    if suffix.isdecimal():
                        string_ids.add(int(suffix))

        arg0_type, field_accesses, float_constants, catch_count, ctree_error = _extract_ctree(ea, ctx)
        entry = {
            "address": ea,
            "name": db.functions.get_name(func) or hex(ea),
            "size": int(func.end_ea - func.start_ea),
            "callees": sorted(callees),
            "stringIds": sorted(string_ids),
            "arg0Type": arg0_type,
            "fieldAccesses": field_accesses,
            "floatConstants": float_constants,
            "catchCount": catch_count,
        }
        if ctree_error:
            entry["ctreeError"] = ctree_error
        methods.append(entry)
    return methods

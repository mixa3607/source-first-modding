"""Ctree AST pruning and call-site analysis passes for IL2CPP Hex-Rays output."""

from __future__ import annotations

from .ast_utils import (
    GC_BARRIER_CALLS,
    call_target_name,
    is_one_num,
    is_var_guard,
    is_zero_num,
    match_nonzero_guard_obj,
    match_zero_guard_obj,
    unwrap_cast,
    walk_subtree,
)

SSE_LANE_ANNOTATIONS = {
    "_mm_unpackhi_ps": "/* sse.lanes: (a.z, b.z, a.w, b.w) */",
    "_mm_movelh_ps": "/* sse.lanes: (a.x, a.y, b.x, b.y) */",
    "_mm_movehl_ps": "/* sse.lanes: (b.z, b.w, a.z, a.w) */",
}


def is_metadata_init_if(insn, metadata_init: str | None, hr, idc) -> bool:
    if not metadata_init or insn.op != hr.cit_if or insn.cif.ielse is not None:
        return False
    guard_ea = match_zero_guard_obj(insn.cif.expr, hr)
    if guard_ea is None:
        return False

    saw_init_call = False
    saw_guard_set = False

    def on_expr(expr) -> None:
        nonlocal saw_init_call, saw_guard_set
        if expr.op == hr.cot_call and call_target_name(expr, hr, idc) == metadata_init:
            saw_init_call = True
        elif expr.op == hr.cot_asg:
            lhs = unwrap_cast(expr.x, hr)
            if lhs is not None and lhs.op == hr.cot_obj and int(lhs.obj_ea) == guard_ea and is_one_num(expr.y, hr):
                saw_guard_set = True

    walk_subtree(insn.cif.ithen, hr, on_expr=on_expr)
    return saw_init_call and saw_guard_set


def is_cctor_init_if(insn, hr, idc) -> bool:
    if insn.op != hr.cit_if or insn.cif.ielse is not None:
        return False
    calls: list[str] = []
    stmt_count = 0

    def on_insn(node) -> None:
        nonlocal stmt_count
        if node.op not in (hr.cit_block,):
            stmt_count += 1

    def on_expr(expr) -> None:
        if expr.op == hr.cot_call:
            name = call_target_name(expr, hr, idc)
            if name:
                calls.append(name)

    walk_subtree(insn.cif.ithen, hr, on_insn=on_insn, on_expr=on_expr)
    return stmt_count == 1 and calls == ["il2cpp_runtime_class_init"]


def is_pure_gc_write_barrier(node, hr, idc, *, allow_extra_ops: bool = False) -> bool:
    """Return True if subtree is a Boehm/IL2CPP GC write-barrier snippet."""
    saw_prefetch = False
    saw_cas = False
    disallowed = False

    forbidden_insns = {
        getattr(hr, name, -999)
        for name in ("cit_if", "cit_for", "cit_while", "cit_switch", "cit_return", "cit_goto", "cit_break", "cit_continue")
    }
    memptr_op = getattr(hr, "cot_memptr", -999)

    def on_insn(insn) -> None:
        nonlocal disallowed
        if insn.op in forbidden_insns:
            disallowed = True

    def on_expr(expr) -> None:
        nonlocal saw_prefetch, saw_cas, disallowed
        if expr.op == hr.cot_call:
            name = call_target_name(expr, hr, idc)
            if name == "_m_prefetchw":
                saw_prefetch = True
            elif name == "_InterlockedCompareExchange64":
                saw_cas = True
            elif not allow_extra_ops or name not in GC_BARRIER_CALLS:
                disallowed = True
        elif not allow_extra_ops and expr.op == memptr_op:
            disallowed = True

    walk_subtree(node, hr, on_insn=on_insn, on_expr=on_expr)
    return saw_prefetch and saw_cas and (allow_extra_ops or not disallowed)


def is_gc_write_barrier_if(insn, gc_globals: set[int], hr, idc) -> bool:
    if insn.op != hr.cit_if or insn.cif.ielse is not None:
        return False
    guard_obj = match_nonzero_guard_obj(insn.cif.expr, hr)
    if guard_obj is not None and guard_obj in gc_globals:
        return is_pure_gc_write_barrier(insn.cif.ithen, hr, idc, allow_extra_ops=True)
    if is_var_guard(insn.cif.expr, hr):
        return is_pure_gc_write_barrier(insn.cif.ithen, hr, idc, allow_extra_ops=False)
    return False


def is_gc_write_barrier_do(insn, hr, idc) -> bool:
    if insn.op != hr.cit_do:
        return False
    return is_pure_gc_write_barrier(insn, hr, idc, allow_extra_ops=False)


def _is_prefetch_expr_insn(insn, hr, idc) -> bool:
    if insn.op != hr.cit_expr or insn.cexpr is None or insn.cexpr.op != hr.cot_call:
        return False
    return call_target_name(insn.cexpr, hr, idc) == "_m_prefetchw"


def prune_block_statements(stmts: list, helpers: dict, hr, idc) -> list:
    """Pure-Python list filter for unit tests and in-place block pruning."""
    metadata_init = helpers.get("metadataInit")
    gc_globals = {int(g) for g in (helpers.get("gcWriteBarrierGlobals") or ())}
    kept: list = []
    for idx, stmt in enumerate(stmts):
        if is_metadata_init_if(stmt, metadata_init, hr, idc):
            continue
        if is_cctor_init_if(stmt, hr, idc):
            continue
        if is_gc_write_barrier_if(stmt, gc_globals, hr, idc):
            continue
        if is_gc_write_barrier_do(stmt, hr, idc):
            if kept and _is_prefetch_expr_insn(kept[-1], hr, idc):
                kept.pop()
            continue
        if _is_prefetch_expr_insn(stmt, hr, idc) and idx + 1 < len(stmts) and is_gc_write_barrier_do(stmts[idx + 1], hr, idc):
            continue
        kept.append(stmt)
    return kept


def prune_ctree_boilerplate(cfunc, helpers: dict, hr, idc) -> int:
    """Replace boilerplate statements in-place with cit_empty across all blocks of cfunc.body."""
    metadata_init = helpers.get("metadataInit")
    gc_globals = {int(g) for g in (helpers.get("gcWriteBarrierGlobals") or ())}
    pruned = 0

    def _erase_insn(insn) -> None:
        nonlocal pruned
        insn.cleanup()
        insn.op = hr.cit_empty
        pruned += 1

    def on_insn(node) -> None:
        if node.op != hr.cit_block or getattr(node, "cblock", None) is None:
            return
        stmts = list(node.cblock)
        for idx, stmt in enumerate(stmts):
            if (
                is_metadata_init_if(stmt, metadata_init, hr, idc)
                or is_cctor_init_if(stmt, hr, idc)
                or is_gc_write_barrier_if(stmt, gc_globals, hr, idc)
            ):
                _erase_insn(stmt)
            elif is_gc_write_barrier_do(stmt, hr, idc):
                if idx > 0 and _is_prefetch_expr_insn(stmts[idx - 1], hr, idc):
                    _erase_insn(stmts[idx - 1])
                _erase_insn(stmt)

    walk_subtree(cfunc.body, hr, on_insn=on_insn)
    return pruned


def describe_sse_call(call_expr, hr, idc) -> str | None:
    """Decode SSE lane-packing/shuffle annotations directly from a cot_call AST node."""
    name = call_target_name(call_expr, hr, idc)
    if not name:
        return None
    if name in SSE_LANE_ANNOTATIONS:
        return SSE_LANE_ANNOTATIONS[name]
    args = getattr(call_expr, "a", None) or ()
    if name == "_mm_unpacklo_ps":
        zero_second = len(args) >= 2 and is_zero_num(args[1], hr)
        return "/* sse.lanes: (a.x, 0, a.y, 0) */" if zero_second else "/* sse.lanes: (a.x, b.x, a.y, b.y) */"
    if name == "_mm_shuffle_ps" and len(args) >= 3:
        imm_expr = unwrap_cast(args[2], hr)
        if imm_expr is not None and imm_expr.op == hr.cot_num:
            imm = int(imm_expr.n._value) & 0xFF
            lane = lambda shift: "xyzw"[(imm >> shift) & 3]
            return f"/* sse.lanes imm={imm}: (a.{lane(0)}, a.{lane(2)}, b.{lane(4)}, b.{lane(6)}) */"
    return None


def match_vtable_call(call_expr, hr) -> tuple[str, str, int] | None:
    """Inspect a cot_call AST node for `((...)(recv->klass->vtable._NN_Name.methodPtr))(recv, ..., recv->klass->vtable._NN_Name.method)`.

    Returns `(slot_num_str, method_name, middle_arg_count)` when verified structurally on the AST, else None.
    """
    if call_expr.op != hr.cot_call:
        return None
    args = list(getattr(call_expr, "a", None) or ())
    if len(args) < 2:
        return None

    def _memptr_name(e) -> str | None:
        if e is None:
            return None
        if hasattr(e, "member_name"):
            return e.member_name
        parent_t = getattr(getattr(e, "x", None), "type", None)
        if parent_t is None:
            return None
        if hasattr(parent_t, "is_ptr") and parent_t.is_ptr():
            parent_t = parent_t.get_pointed_object()
        udm = getattr(hr, "udm_t", None)
        if udm is not None and hasattr(parent_t, "find_udm"):
            member = udm()
            member.offset = int(e.m) * 8
            if parent_t.find_udm(member, 0x0002) >= 0:  # STRMEM_OFFSET
                return member.name
        return None

    callee = unwrap_cast(call_expr.x, hr)
    if callee is None or callee.op != getattr(hr, "cot_memref", -999):
        return None
    if _memptr_name(callee) != "methodPtr":
        return None

    slot_node = unwrap_cast(callee.x, hr)
    if slot_node is None or slot_node.op != getattr(hr, "cot_memref", -999):
        return None
    slot_field = _memptr_name(slot_node) or ""
    if not slot_field.startswith("_"):
        return None
    parts = slot_field[1:].split("_", 1)
    if len(parts) != 2 or not parts[0].isdigit() or not parts[1]:
        return None

    vtable_node = unwrap_cast(slot_node.x, hr)
    if vtable_node is None or vtable_node.op != getattr(hr, "cot_memptr", -999):
        return None
    if _memptr_name(vtable_node) != "vtable":
        return None

    klass_node = unwrap_cast(vtable_node.x, hr)
    if klass_node is None or klass_node.op != getattr(hr, "cot_memptr", -999):
        return None
    if _memptr_name(klass_node) != "klass":
        return None

    recv_expr = unwrap_cast(klass_node.x, hr)
    first_arg = unwrap_cast(args[0], hr)
    last_arg = unwrap_cast(args[-1], hr)
    if recv_expr is None or first_arg is None or last_arg is None:
        return None

    # Verify receiver identity matches first argument (same lvar or same expression text)
    if recv_expr.op == hr.cot_var and first_arg.op == hr.cot_var:
        if recv_expr.v.idx != first_arg.v.idx:
            return None
    elif recv_expr.op != first_arg.op:
        return None

    if last_arg.op != getattr(hr, "cot_memref", -999) or _memptr_name(last_arg) != "method":
        return None

    return parts[0], parts[1], len(args) - 2


def count_il2cpp_catches(cfunc, hr, idc) -> int:
    """Count IL2CPP exception catch handlers directly from Hex-Rays cit_try AST nodes."""
    count = 0
    cit_try = getattr(hr, "cit_try", -999)

    def on_insn(node) -> None:
        nonlocal count
        if node.op != cit_try or getattr(node, "ctry", None) is None:
            return
        for catch in getattr(node.ctry, "catch", None) or ():
            has_assignable = False

            def check_call(expr) -> None:
                nonlocal has_assignable
                if expr.op == hr.cot_call and call_target_name(expr, hr, idc) == "il2cpp_class_is_assignable_from":
                    has_assignable = True

            walk_subtree(getattr(catch, "body", None), hr, on_expr=check_call)
            if has_assignable:
                count += 1

    walk_subtree(cfunc.body, hr, on_insn=on_insn)
    return count

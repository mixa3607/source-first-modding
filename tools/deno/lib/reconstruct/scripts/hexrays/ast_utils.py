"""Shared Hex-Rays Ctree AST inspection helpers."""

from __future__ import annotations

GC_BARRIER_CALLS = frozenset({"_m_prefetchw", "_InterlockedCompareExchange64"})


def unwrap_cast(expr, hr):
    while expr is not None and expr.op == hr.cot_cast:
        expr = expr.x
    return expr


def call_target_name(call_expr, hr, idc) -> str | None:
    callee = unwrap_cast(call_expr.x, hr)
    if callee is None:
        return None
    if callee.op == hr.cot_helper:
        return getattr(callee, "helper", None) or None
    if callee.op == hr.cot_obj:
        return idc.get_name(callee.obj_ea) or None
    return None


def is_zero_num(expr, hr) -> bool:
    inner = unwrap_cast(expr, hr)
    return inner is not None and inner.op == hr.cot_num and inner.n._value == 0


def is_one_num(expr, hr) -> bool:
    inner = unwrap_cast(expr, hr)
    return inner is not None and inner.op == hr.cot_num and inner.n._value == 1


def match_zero_guard_obj(cond, hr) -> int | None:
    """Match `!obj` or `obj == 0` and return `obj_ea`, or None."""
    c = unwrap_cast(cond, hr)
    if c is None:
        return None
    if c.op == hr.cot_lnot:
        inner = unwrap_cast(c.x, hr)
        if inner is not None and inner.op == hr.cot_obj:
            return int(inner.obj_ea)
        return None
    if c.op == hr.cot_eq:
        lhs, rhs = unwrap_cast(c.x, hr), unwrap_cast(c.y, hr)
        if lhs is not None and lhs.op == hr.cot_obj and is_zero_num(rhs, hr):
            return int(lhs.obj_ea)
        if rhs is not None and rhs.op == hr.cot_obj and is_zero_num(lhs, hr):
            return int(rhs.obj_ea)
    return None


def match_nonzero_guard_obj(cond, hr) -> int | None:
    """Match `obj` or `obj != 0` and return `obj_ea`, or None."""
    c = unwrap_cast(cond, hr)
    if c is None:
        return None
    if c.op == hr.cot_obj:
        return int(c.obj_ea)
    if c.op == hr.cot_ne:
        lhs, rhs = unwrap_cast(c.x, hr), unwrap_cast(c.y, hr)
        if lhs is not None and lhs.op == hr.cot_obj and is_zero_num(rhs, hr):
            return int(lhs.obj_ea)
        if rhs is not None and rhs.op == hr.cot_obj and is_zero_num(lhs, hr):
            return int(rhs.obj_ea)
    return None


def is_var_guard(cond, hr) -> bool:
    """Match `vN`, `!vN`, `vN != 0`, or `vN == 0`."""
    c = unwrap_cast(cond, hr)
    if c is None:
        return False
    if c.op == hr.cot_var:
        return True
    if c.op == hr.cot_lnot:
        inner = unwrap_cast(c.x, hr)
        return inner is not None and inner.op == hr.cot_var
    if c.op in (hr.cot_eq, hr.cot_ne):
        lhs, rhs = unwrap_cast(c.x, hr), unwrap_cast(c.y, hr)
        if lhs is not None and lhs.op == hr.cot_var and is_zero_num(rhs, hr):
            return True
        if rhs is not None and rhs.op == hr.cot_var and is_zero_num(lhs, hr):
            return True
    return False


def walk_subtree(node, hr, on_insn=None, on_expr=None) -> None:
    """Portable recursive walk over cinsn_t/cexpr_t (works in both IDA and Python unit tests)."""
    if node is None:
        return
    op = getattr(node, "op", None)
    if op is None:
        return

    is_insn = hasattr(node, "cblock") or hasattr(node, "cif") or hasattr(node, "cexpr") or hasattr(node, "cdo") or hasattr(node, "ctry")
    if is_insn and on_insn is not None:
        on_insn(node)
    elif not is_insn and on_expr is not None:
        on_expr(node)

    if op == hr.cit_block and getattr(node, "cblock", None) is not None:
        for child in node.cblock:
            walk_subtree(child, hr, on_insn, on_expr)
    elif op == hr.cit_if and getattr(node, "cif", None) is not None:
        walk_subtree(node.cif.expr, hr, on_insn, on_expr)
        walk_subtree(node.cif.ithen, hr, on_insn, on_expr)
        walk_subtree(node.cif.ielse, hr, on_insn, on_expr)
    elif op == hr.cit_expr and getattr(node, "cexpr", None) is not None:
        walk_subtree(node.cexpr, hr, on_insn, on_expr)
    elif op == hr.cit_do and getattr(node, "cdo", None) is not None:
        walk_subtree(node.cdo.body, hr, on_insn, on_expr)
        walk_subtree(node.cdo.expr, hr, on_insn, on_expr)
    elif op == getattr(hr, "cit_while", -999) and getattr(node, "cwhile", None) is not None:
        walk_subtree(node.cwhile.expr, hr, on_insn, on_expr)
        walk_subtree(node.cwhile.body, hr, on_insn, on_expr)
    elif op == getattr(hr, "cit_for", -999) and getattr(node, "cfor", None) is not None:
        walk_subtree(node.cfor.init, hr, on_insn, on_expr)
        walk_subtree(node.cfor.expr, hr, on_insn, on_expr)
        walk_subtree(node.cfor.step, hr, on_insn, on_expr)
        walk_subtree(node.cfor.body, hr, on_insn, on_expr)
    elif op == getattr(hr, "cit_return", -999) and getattr(node, "creturn", None) is not None:
        walk_subtree(node.creturn.expr, hr, on_insn, on_expr)
    elif op == getattr(hr, "cit_try", -999) and getattr(node, "ctry", None) is not None:
        walk_subtree(node.ctry.body, hr, on_insn, on_expr)
        for catch in getattr(node.ctry, "catch", None) or ():
            walk_subtree(getattr(catch, "body", None), hr, on_insn, on_expr)
    else:
        for attr in ("x", "y", "z"):
            child = getattr(node, attr, None)
            if child is not None:
                walk_subtree(child, hr, on_insn, on_expr)
        args = getattr(node, "a", None)
        if args is not None:
            for arg in args:
                walk_subtree(arg, hr, on_insn, on_expr)

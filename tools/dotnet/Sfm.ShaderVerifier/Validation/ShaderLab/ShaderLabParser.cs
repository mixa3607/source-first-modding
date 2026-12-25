namespace Sfm.ShaderVerifier.Validation.ShaderLab;

internal enum SubShaderEntryKind
{
    ExplicitPass,
    UsePass,
    GrabPass,
    SurfaceProgram,
}

internal sealed record SubShaderEntry(
    SubShaderEntryKind Kind,
    MutablePassState? State = null,
    Dictionary<string, string>? Tags = null,
    SurfacePragmaInfo? SurfacePragma = null)
{
    public static SubShaderEntry Explicit(MutablePassState state, Dictionary<string, string> tags) =>
        new(SubShaderEntryKind.ExplicitPass, state, tags);

    public static SubShaderEntry UsePass() => new(SubShaderEntryKind.UsePass);

    public static SubShaderEntry GrabPass() => new(SubShaderEntryKind.GrabPass);

    public static SubShaderEntry Surface(SurfacePragmaInfo pragma) =>
        new(SubShaderEntryKind.SurfaceProgram, SurfacePragma: pragma);
}

internal sealed record ParsedSubShader(
    MutablePassState State,
    Dictionary<string, string> Tags,
    List<SubShaderEntry> Entries);

internal static class ShaderLabParser
{
    internal static ParsedSubShader? ParseFirstSubShader(List<ShaderLabToken> tokens)
    {
        var i = 0;
        while (i < tokens.Count)
        {
            if (tokens[i].IsWord("Shader") && i + 2 < tokens.Count &&
                tokens[i + 1].Kind == ShaderLabTokenKind.String && tokens[i + 2].Kind == ShaderLabTokenKind.LBrace)
            {
                i += 3;
                break;
            }

            i++;
        }

        if (i >= tokens.Count)
            i = 0;

        return FindSubShaderInContainer(tokens, ref i, new MutablePassState(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
    }

    private static ParsedSubShader? FindSubShaderInContainer(
        List<ShaderLabToken> tokens,
        ref int i,
        MutablePassState inheritedState,
        Dictionary<string, string> inheritedTags)
    {
        while (i < tokens.Count && tokens[i].Kind != ShaderLabTokenKind.RBrace)
        {
            if (tokens[i].IsWord("Properties") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
            {
                i = SkipBlock(tokens, i + 1);
                continue;
            }

            if (tokens[i].IsWord("Category") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
            {
                i += 2;
                var catState = inheritedState.Clone();
                var catTags = new Dictionary<string, string>(inheritedTags, StringComparer.OrdinalIgnoreCase);
                var nested = FindSubShaderInContainer(tokens, ref i, catState, catTags);
                if (nested is not null)
                    return nested;

                if (i < tokens.Count && tokens[i].Kind == ShaderLabTokenKind.RBrace)
                    i++;
                continue;
            }

            if (tokens[i].IsWord("SubShader") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
            {
                i += 2;
                return ParseSubShaderBody(tokens, ref i, inheritedState, inheritedTags);
            }

            if (TryParseStateCommand(tokens, ref i, inheritedState, inheritedTags))
                continue;

            if (tokens[i].Kind == ShaderLabTokenKind.LBrace)
                i = SkipBlock(tokens, i);
            else
                i++;
        }

        return null;
    }

    private static ParsedSubShader ParseSubShaderBody(
        List<ShaderLabToken> tokens,
        ref int i,
        MutablePassState inheritedState,
        Dictionary<string, string> inheritedTags)
    {
        var state = inheritedState.Clone();
        var tags = new Dictionary<string, string>(inheritedTags, StringComparer.OrdinalIgnoreCase);
        var entries = new List<SubShaderEntry>();

        while (i < tokens.Count && tokens[i].Kind != ShaderLabTokenKind.RBrace)
        {
            if (tokens[i].Kind == ShaderLabTokenKind.SurfacePragma)
            {
                entries.Add(SubShaderEntry.Surface(SurfaceShaderStateModel.ParseSurfacePragma(tokens[i].Value)));
                i++;
                continue;
            }

            if (tokens[i].IsWord("Pass") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
            {
                i += 2;
                var passState = new MutablePassState();
                var passTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (i < tokens.Count && tokens[i].Kind != ShaderLabTokenKind.RBrace)
                {
                    if (TryParseStateCommand(tokens, ref i, passState, passTags))
                        continue;

                    if (tokens[i].Kind == ShaderLabTokenKind.LBrace)
                        i = SkipBlock(tokens, i);
                    else
                        i++;
                }

                if (i < tokens.Count && tokens[i].Kind == ShaderLabTokenKind.RBrace)
                    i++;
                entries.Add(SubShaderEntry.Explicit(passState, passTags));
                continue;
            }

            if (tokens[i].IsWord("UsePass") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.String)
            {
                entries.Add(SubShaderEntry.UsePass());
                i += 2;
                continue;
            }

            if (tokens[i].IsWord("GrabPass") && i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
            {
                i = SkipBlock(tokens, i + 1);
                entries.Add(SubShaderEntry.GrabPass());
                continue;
            }

            if (TryParseStateCommand(tokens, ref i, state, tags))
                continue;

            if (tokens[i].Kind == ShaderLabTokenKind.LBrace)
                i = SkipBlock(tokens, i);
            else
                i++;
        }

        if (i < tokens.Count && tokens[i].Kind == ShaderLabTokenKind.RBrace)
            i++;

        return new ParsedSubShader(state, tags, entries);
    }

    private static bool TryParseStateCommand(
        List<ShaderLabToken> tokens,
        ref int i,
        MutablePassState state,
        Dictionary<string, string> tags)
    {
        if (tokens[i].Kind != ShaderLabTokenKind.Word)
            return false;

        var kw = tokens[i].Value;

        if (kw.Equals("Tags", StringComparison.OrdinalIgnoreCase) &&
            i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
        {
            i += 2;
            while (i < tokens.Count && tokens[i].Kind != ShaderLabTokenKind.RBrace)
            {
                if (tokens[i].Kind == ShaderLabTokenKind.String &&
                    i + 2 < tokens.Count &&
                    tokens[i + 1].Kind == ShaderLabTokenKind.Equals &&
                    tokens[i + 2].Kind == ShaderLabTokenKind.String)
                {
                    tags[tokens[i].Value] = tokens[i + 2].Value;
                    i += 3;
                }
                else
                {
                    i++;
                }
            }

            if (i < tokens.Count && tokens[i].Kind == ShaderLabTokenKind.RBrace)
                i++;
            return true;
        }

        if (kw.Equals("Cull", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
        {
            state.Cull = ShaderLabKeywords.ParseValue(tokens[i + 1], ShaderLabKeywords.Cull);
            i += 2;
            return true;
        }

        if (kw.Equals("ZWrite", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
        {
            state.ZWrite = ShaderLabKeywords.ParseValue(tokens[i + 1], ShaderLabKeywords.OnOff);
            i += 2;
            return true;
        }

        if (kw.Equals("ZTest", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
        {
            state.ZTest = ShaderLabKeywords.ParseValue(tokens[i + 1], ShaderLabKeywords.Compare);
            i += 2;
            return true;
        }

        if (kw.Equals("AlphaToMask", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
        {
            state.AlphaToMask = ShaderLabKeywords.ParseValue(tokens[i + 1], ShaderLabKeywords.OnOff);
            i += 2;
            return true;
        }

        if (kw.Equals("ColorMask", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
        {
            var maskVal = ShaderLabKeywords.ParseColorMask(tokens[i + 1]);
            var next = i + 2;
            var rtIndex = 0;
            if (next < tokens.Count && TryParseRenderTargetIndex(tokens[next], out var parsedRt))
            {
                rtIndex = parsedRt;
                next++;
            }

            if (rtIndex == 0)
                state.ColorMask = maskVal;
            i = next;
            return true;
        }

        if (kw.Equals("Offset", StringComparison.OrdinalIgnoreCase) &&
            i + 3 < tokens.Count && tokens[i + 2].Kind == ShaderLabTokenKind.Comma)
        {
            state.OffsetFactor = ShaderLabKeywords.ParseNumericOrProperty(tokens[i + 1]);
            state.OffsetUnits = ShaderLabKeywords.ParseNumericOrProperty(tokens[i + 3]);
            i += 4;
            return true;
        }

        if (kw.Equals("Blend", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            return TryParseBlendCommand(tokens, ref i, state);

        if (kw.Equals("BlendOp", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
            return TryParseBlendOpCommand(tokens, ref i, state);

        if (kw.Equals("Stencil", StringComparison.OrdinalIgnoreCase) &&
            i + 1 < tokens.Count && tokens[i + 1].Kind == ShaderLabTokenKind.LBrace)
        {
            i += 2;
            ParseStencilBlock(tokens, ref i, state);
            return true;
        }

        return false;
    }

    private static bool TryParseBlendCommand(List<ShaderLabToken> tokens, ref int i, MutablePassState state)
    {
        var j = i + 1;
        var rtIndex = 0;
        if (TryParseRenderTargetIndex(tokens[j], out var parsedRt) &&
            IsBlendTargetIndexPrefix(tokens, j))
        {
            rtIndex = parsedRt;
            j++;
        }

        if (j < tokens.Count && tokens[j].IsWord("Off"))
        {
            if (rtIndex == 0)
            {
                state.SrcBlend = ParsedStateValue.Literal(1);
                state.DestBlend = ParsedStateValue.Literal(0);
                state.SrcBlendAlpha = ParsedStateValue.Literal(1);
                state.DestBlendAlpha = ParsedStateValue.Literal(0);
            }

            i = j + 1;
            return true;
        }

        if (j + 1 >= tokens.Count)
            return false;

        var src = ShaderLabKeywords.ParseValue(tokens[j], ShaderLabKeywords.BlendFactor);
        var dst = ShaderLabKeywords.ParseValue(tokens[j + 1], ShaderLabKeywords.BlendFactor);
        j += 2;

        ParsedStateValue srcA;
        ParsedStateValue dstA;
        if (j + 2 < tokens.Count && tokens[j].Kind == ShaderLabTokenKind.Comma)
        {
            srcA = ShaderLabKeywords.ParseValue(tokens[j + 1], ShaderLabKeywords.BlendFactor);
            dstA = ShaderLabKeywords.ParseValue(tokens[j + 2], ShaderLabKeywords.BlendFactor);
            j += 3;
        }
        else
        {
            srcA = src;
            dstA = dst;
        }

        if (rtIndex == 0)
        {
            state.SrcBlend = src;
            state.DestBlend = dst;
            state.SrcBlendAlpha = srcA;
            state.DestBlendAlpha = dstA;
        }

        i = j;
        return true;
    }

    private static bool TryParseBlendOpCommand(List<ShaderLabToken> tokens, ref int i, MutablePassState state)
    {
        var j = i + 1;
        var rtIndex = 0;
        if (TryParseRenderTargetIndex(tokens[j], out var parsedRt) &&
            j + 1 < tokens.Count && IsBlendOpToken(tokens[j + 1]))
        {
            rtIndex = parsedRt;
            j++;
        }

        var op = ShaderLabKeywords.ParseValue(tokens[j], ShaderLabKeywords.BlendOp);
        j++;

        ParsedStateValue opA;
        if (j + 1 < tokens.Count && tokens[j].Kind == ShaderLabTokenKind.Comma)
        {
            opA = ShaderLabKeywords.ParseValue(tokens[j + 1], ShaderLabKeywords.BlendOp);
            j += 2;
        }
        else
        {
            opA = op;
        }

        if (rtIndex == 0)
        {
            state.BlendOp = op;
            state.BlendOpAlpha = opA;
        }

        i = j;
        return true;
    }

    private static void ParseStencilBlock(List<ShaderLabToken> tokens, ref int i, MutablePassState state)
    {
        while (i < tokens.Count && tokens[i].Kind != ShaderLabTokenKind.RBrace)
        {
            if (tokens[i].Kind != ShaderLabTokenKind.Word)
            {
                i = tokens[i].Kind == ShaderLabTokenKind.LBrace ? SkipBlock(tokens, i) : i + 1;
                continue;
            }

            var kw = tokens[i].Value;
            i++;
            if (i >= tokens.Count || tokens[i].Kind == ShaderLabTokenKind.RBrace)
                break;

            if (kw.Equals("Ref", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilRef = ShaderLabKeywords.ParseNumericOrProperty(tokens[i]);
                i++;
            }
            else if (kw.Equals("ReadMask", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilReadMask = ShaderLabKeywords.ParseNumericOrProperty(tokens[i]);
                i++;
            }
            else if (kw.Equals("WriteMask", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilWriteMask = ShaderLabKeywords.ParseNumericOrProperty(tokens[i]);
                i++;
            }
            else if (kw.Equals("Comp", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilComp = ShaderLabKeywords.ParseValue(tokens[i], ShaderLabKeywords.Compare);
                i++;
            }
            else if (kw.Equals("Pass", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilPass = ShaderLabKeywords.ParseValue(tokens[i], ShaderLabKeywords.StencilOp);
                i++;
            }
            else if (kw.Equals("Fail", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilFail = ShaderLabKeywords.ParseValue(tokens[i], ShaderLabKeywords.StencilOp);
                i++;
            }
            else if (kw.Equals("ZFail", StringComparison.OrdinalIgnoreCase))
            {
                state.StencilZFail = ShaderLabKeywords.ParseValue(tokens[i], ShaderLabKeywords.StencilOp);
                i++;
            }
            else if (kw.Equals("CompFront", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("PassFront", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("FailFront", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("ZFailFront", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("CompBack", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("PassBack", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("FailBack", StringComparison.OrdinalIgnoreCase) ||
                     kw.Equals("ZFailBack", StringComparison.OrdinalIgnoreCase))
            {
                i++;
            }
            else if (tokens[i].Kind == ShaderLabTokenKind.LBrace)
            {
                i = SkipBlock(tokens, i);
            }
            else
            {
                i++;
            }
        }

        if (i < tokens.Count && tokens[i].Kind == ShaderLabTokenKind.RBrace)
            i++;
    }

    private static bool TryParseRenderTargetIndex(ShaderLabToken token, out int rtIndex)
    {
        if (token.Kind == ShaderLabTokenKind.Word &&
            token.Value.Length == 1 &&
            token.Value[0] >= '0' && token.Value[0] <= '7')
        {
            rtIndex = token.Value[0] - '0';
            return true;
        }

        rtIndex = 0;
        return false;
    }

    private static bool IsBlendTargetIndexPrefix(List<ShaderLabToken> tokens, int idx)
    {
        if (idx + 1 >= tokens.Count)
            return false;

        if (tokens[idx + 1].IsWord("Off"))
            return true;

        return idx + 2 < tokens.Count &&
               IsBlendFactorToken(tokens[idx + 1]) &&
               IsBlendFactorToken(tokens[idx + 2]);
    }

    private static bool IsBlendFactorToken(ShaderLabToken token) =>
        token.Kind == ShaderLabTokenKind.BracketRef ||
        (token.Kind == ShaderLabTokenKind.Word && ShaderLabKeywords.BlendFactor.ContainsKey(token.Value));

    private static bool IsBlendOpToken(ShaderLabToken token) =>
        token.Kind == ShaderLabTokenKind.BracketRef ||
        (token.Kind == ShaderLabTokenKind.Word && ShaderLabKeywords.BlendOp.ContainsKey(token.Value));

    private static int SkipBlock(List<ShaderLabToken> tokens, int openBraceIndex)
    {
        var depth = 1;
        var i = openBraceIndex + 1;
        while (i < tokens.Count && depth > 0)
        {
            if (tokens[i].Kind == ShaderLabTokenKind.LBrace)
                depth++;
            else if (tokens[i].Kind == ShaderLabTokenKind.RBrace)
                depth--;
            i++;
        }

        return i;
    }
}

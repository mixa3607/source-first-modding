using System.Buffers.Binary;
using System.Numerics;
using Sfm.Common.Models;
using Sfm.ShaderVerifier.Validation;
using Sfm.UnityShaderCompiler;
using Vortice.Direct3D;

namespace Sfm.ShaderVerifier.Warp;

public enum ProbeMode
{
    Default,
    ZeroFallback,
    NegativeFallback,
}

public static class ProbeUniforms
{
    private static readonly double[] RangeFractions = [0.02, 0.25, 0.55, 0.85];

    public static Dictionary<string, float[]> BuildLogicalUniforms(
        int frame,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        ProbeMode probeMode,
        IReadOnlyDictionary<string, float[]>? texelSizes = null,
        IReadOnlyDictionary<string, float[]>? computeHints = null)
    {
        var env = new Dictionary<string, float[]>(StringComparer.Ordinal);
        var f = frame * 0.25f;

        float[] mObj =
        [
            0.85f + (0.05f * f), 0.04f * f, -0.02f, 0.0f,
            -0.03f * f, 0.88f - (0.04f * f), 0.03f, 0.0f,
            0.02f, -0.02f, 0.90f, 0.0f,
            0.04f - (0.02f * f), -0.03f + (0.02f * f), 0.05f, 1.0f,
        ];
        float[] mV =
        [
            0.96f, 0.02f * f, 0.01f, 0.0f,
            -0.02f * f, 0.97f, -0.01f, 0.0f,
            -0.01f, 0.01f, 0.95f, 0.0f,
            0.05f + (0.02f * f), -0.04f + (0.01f * f), 0.06f, 1.0f,
        ];
        float[] mP =
        [
            0.95f, 0.0f, 0.0f, 0.02f,
            0.0f, 0.96f, 0.0f, -0.01f,
            0.0f, 0.0f, 0.52f, 0.14f,
            0.02f, -0.02f, 0.08f, 1.04f,
        ];
        var mVp = MulColMajor(mP, mV);
        var mMvp = MulColMajor(mVp, mObj);
        var mMv = MulColMajor(mV, mObj);
        var mWorldToObj = InvertColMajor(mObj);
        var mInvV = InvertColMajor(mV);

        env["unity_ObjectToWorld"] = mObj;
        env["unity_WorldToObject"] = mWorldToObj;
        env["unity_MatrixVP"] = mVp;
        env["UNITY_MATRIX_MVP"] = mMvp;
        env["glstate_matrix_mvp"] = mMvp;
        env["glstate_matrix_modelview0"] = mMv;
        env["UNITY_MATRIX_MV"] = mMv;
        env["unity_MatrixV"] = mV;
        env["glstate_matrix_projection"] = mP;
        env["unity_MatrixInvV"] = mInvV;
        env["unity_CameraToWorld"] = mInvV;

        const float nearP = 0.1f;
        const float farP = 2.5f;
        const float zc = farP / nearP;
        env["unity_OrthoParams"] = [1280.0f, 720.0f, 0.0f, 0.0f];
        env["_ProjectionParams"] = [-1.0f, nearP, farP, 1.0f / farP];
        env["_ScreenParams"] = [1280.0f, 720.0f, 1.0f + (1.0f / 1280.0f), 1.0f + (1.0f / 720.0f)];
        env["_ZBufferParams"] = [1.0f - zc, zc, (1.0f - zc) / farP, zc / farP];
        env["_WorldSpaceCameraPos"] = [0.3f + f, 0.5f - (0.2f * f), -3.5f, 1.0f];
        var t = 1.5f + f;
        env["_Time"] = [t / 20f, t, t * 2f, t * 3f];
        env["_SinTime"] = [MathF.Sin(t / 8f), MathF.Sin(t / 4f), MathF.Sin(t / 2f), MathF.Sin(t)];
        env["_CosTime"] = [MathF.Cos(t / 8f), MathF.Cos(t / 4f), MathF.Cos(t / 2f), MathF.Cos(t)];
        env["unity_FogParams"] = [0.08f + (0.02f * f), 0.12f + (0.02f * f), -0.02f, 1.2f];
        env["unity_FogColor"] = [0.35f, 0.45f, 0.55f, 1.0f];
        env["unity_ColorSpaceGrey"] = [0.214f, 0.214f, 0.214f, 0.5f];
        env["unity_ColorSpaceDouble"] = [4.5947938f, 4.5947938f, 4.5947938f, 2.0f];
        env["unity_ColorSpaceLuminance"] = [0.0396819152f, 0.45802179f, 0.00609653955f, 1.0f];
        env["_TextureSampleAdd"] = [0.0f, 0.0f, 0.0f, 0.0f];
        env["_ClipRect"] = [-0.8f + (0.1f * f), -0.7f, 0.8f, 0.75f - (0.1f * f)];
        env["_CropRegion"] = [0.05f, 0.05f, 0.95f, 0.95f];
        env["unity_WorldTransformParams"] = [0.0f, 0.0f, 0.0f, 1.0f];

        foreach (var h in propHints.Values)
        {
            var def = h.Def;
            if (h.Type == 3 && def.Length >= 3)
            {
                var lo = Math.Min(def[1], def[2]);
                var hi = Math.Max(def[1], def[2]);
                // Huge ranges like Range(0, 1000000) for time/seed uniforms cause float32 ULP > 0.1 inside sin().
                if (hi - lo > 1000.0)
                    hi = lo + 100.0;

                float v;
                if (probeMode == ProbeMode.NegativeFallback)
                {
                    v = Math.Min((float)lo, -1.5f) - (0.25f * frame);
                }
                else
                {
                    var frac = probeMode == ProbeMode.ZeroFallback ? 0.0 : RangeFractions[frame % RangeFractions.Length];
                    v = (float)(lo + ((hi - lo) * frac));
                    if (probeMode == ProbeMode.Default && Math.Abs(v) < 1e-4f)
                        v = 0.05f;
                }

                env[h.Name] = [v, v, v, v];
            }
            else if (h.Type is 0 or 1)
            {
                env[h.Name] =
                [
                    Math.Clamp(0.30f + (0.15f * frame), 0f, 1f),
                    Math.Clamp(0.55f - (0.10f * frame), 0f, 1f),
                    Math.Clamp(0.25f + (0.18f * frame), 0f, 1f),
                    Math.Clamp(0.60f + (0.08f * frame), 0f, 1f),
                ];
            }
            else if (h.Type == 2)
            {
                float v;
                if (probeMode == ProbeMode.NegativeFallback)
                {
                    v = -2.0f - (0.5f * frame);
                }
                else if (probeMode == ProbeMode.ZeroFallback)
                {
                    v = 0.0f;
                }
                else
                {
                    var baseV = def.Length > 0 && Math.Abs(def[0]) > 1e-4 ? (float)def[0] : 0.65f;
                    v = baseV * (0.8f + (0.15f * frame));
                }

                env[h.Name] = [v, v, v, v];
            }
            else if (h.Type == 5)
            {
                float v;
                if (probeMode == ProbeMode.NegativeFallback)
                {
                    v = -2 - frame;
                }
                else if (probeMode == ProbeMode.ZeroFallback)
                {
                    v = 0.0f;
                }
                else
                {
                    var baseInt = def.Length > 0 ? (int)Math.Round(def[0]) : 1;
                    v = Math.Clamp(baseInt + (frame % 2), 0, 4);
                }

                env[h.Name] = [v, v, v, v];
            }
            else if (h.Type == 4)
            {
                env[h.Name + "_ST"] = [1.0f + (0.1f * f), 1.0f - (0.05f * f), 0.05f * f, -0.04f * f];
                env[h.Name + "_TexelSize"] = [1.0f / 64f, 1.0f / 64f, 64.0f, 64.0f];
            }
        }

        if (computeHints is not null)
        {
            foreach (var kv in computeHints)
                env[kv.Key] = kv.Value;
        }

        if (texelSizes is not null)
        {
            foreach (var kv in texelSizes)
                env[kv.Key] = kv.Value;
        }

        return env;
    }

    public static Dictionary<string, float[]> BuildComputeDimensionHints(
        int tex2dSize = 64,
        int tex3dSize = 16,
        int bufferCount = 256)
    {
        var hints = new Dictionary<string, float[]>(StringComparer.Ordinal);
        float[] wVec = [tex2dSize, tex2dSize, tex2dSize, tex2dSize];
        float[] hVec = [tex2dSize, tex2dSize, tex2dSize, tex2dSize];
        float[] dVec = [tex3dSize, tex3dSize, tex3dSize, tex3dSize];
        float[] cVec = [bufferCount, bufferCount, bufferCount, bufferCount];
        float[] sizeVec = [tex2dSize, tex2dSize, 1.0f / tex2dSize, 1.0f / tex2dSize];
        float[] volVec = [tex3dSize, tex3dSize, tex3dSize, 1.0f / tex3dSize];
        float[] scaleOffsetRes = [1.0f, 0.0f, tex2dSize, tex2dSize];
        float[] dimsAndLerp = [tex2dSize, tex2dSize, 1.0f / tex2dSize, 0.5f];

        foreach (var k in new[] { "_Width", "_TexWidth", "_TextureWidth", "_ImageWidth", "Width" })
            hints[k] = wVec;
        foreach (var k in new[] { "_Height", "_TexHeight", "_TextureHeight", "_ImageHeight", "Height" })
            hints[k] = hVec;
        foreach (var k in new[] { "_Depth", "_TexDepth", "_VolumeDepth", "Depth" })
            hints[k] = dVec;
        foreach (var k in new[] { "_Count", "_BufferSize", "_NumElements", "_ElementCount", "_Length", "_TotalCount", "_VertexCount", "_ParticleCount", "Count" })
            hints[k] = cVec;
        foreach (var k in new[] { "_Size", "_Resolution", "_Dimensions", "_TexSize", "_TextureSize", "_ScreenSize" })
            hints[k] = sizeVec;
        foreach (var k in new[] { "_VolumeSize", "_VolumeDimensions" })
            hints[k] = volVec;

        hints["_ScaleOffsetRes"] = scaleOffsetRes;
        hints["_DimensionsAndLerp"] = dimsAndLerp;
        hints["_Params"] = [Math.Min(32, tex2dSize), Math.Min(32, tex2dSize), Math.Min(16, tex3dSize), 1.0f];
        hints["_RcpSize"] = [1.0f / tex2dSize, 1.0f / tex2dSize, tex2dSize, tex2dSize];
        return hints;
    }

    public static float[] GetUniformValues(
        string name,
        int minLen,
        IReadOnlyDictionary<string, float[]> env,
        ProbeMode probeMode)
    {
        if (env.TryGetValue(name, out var found))
        {
            if (found.Length >= minLen)
                return found;

            var padded = new float[minLen];
            for (var i = 0; i < minLen; i++)
                padded[i] = found[i % found.Length];
            return padded;
        }

        if (name.EndsWith("_ST", StringComparison.Ordinal))
            return [1.0f, 1.0f, 0.0f, 0.0f];
        if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            return [1.0f / 64f, 1.0f / 64f, 64.0f, 64.0f];

        var isProtectedUniform =
            name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("glstate_", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Light", StringComparison.OrdinalIgnoreCase);

        if (probeMode == ProbeMode.ZeroFallback && minLen <= 4 && !isProtectedUniform)
            return new float[Math.Max(4, minLen)];

        var h = 2166136261u;
        foreach (var c in name)
        {
            h ^= c;
            h *= 16777619u;
        }

        var arr = new float[Math.Max(4, minLen)];
        if (probeMode == ProbeMode.NegativeFallback && minLen <= 4 && !isProtectedUniform)
        {
            for (var i = 0; i < arr.Length; i++)
            {
                h ^= (uint)(i + 1);
                h *= 16777619u;
                arr[i] = -2.5f + ((h & 0xFFFF) / 65535.0f * 1.0f); // [-2.5, -1.5]
            }

            return arr;
        }

        for (var i = 0; i < arr.Length; i++)
        {
            h ^= (uint)(i + 1);
            h *= 16777619u;
            arr[i] = 0.2f + ((h & 0xFFFF) / 65535.0f * 0.7f);
        }

        return arr;
    }

    public static byte[] BuildConstantBufferBytes(
        ShaderCbLayout cb,
        StageReflectionInfo stageRefl,
        IReadOnlyDictionary<string, float[]> env,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints,
        ProbeMode probeMode)
    {
        var size = Math.Max(16, (Math.Max(cb.Size, 16) + 15) / 16 * 16);
        foreach (var v in cb.Vars)
        {
            var end = v.Offset + ComputeVarByteSpan(v);
            if (end > size)
                size = (end + 15) / 16 * 16;
        }

        var raw = new byte[size];
        var frameFactor = env.TryGetValue("_Time", out var timeVec) && timeVec.Length > 1
            ? timeVec[1] - 1.5f
            : 0.0f;
        foreach (var v in cb.Vars)
        {
            var rows = Math.Max(1, v.Rows);
            var cols = Math.Max(1, v.Cols);
            var arrayCount = Math.Max(1, v.ArraySize);
            var elemScalars = rows * cols;
            var totalScalars = elemScalars * arrayCount;
            var isMatrixLike = v.IsMatrix || (rows >= 3 && cols >= 3);
            var vals = isMatrixLike && !env.ContainsKey(v.Name)
                ? SynthesizeMatrixValues(v.Name, rows, cols, arrayCount, frameFactor)
                : GetUniformValues(
                    v.Name,
                    v.IsMatrix ? Math.Max(16, totalScalars) : Math.Max(4, totalScalars),
                    env,
                    probeMode);

            var varType = ResolveVarType(v, stageRefl, propHints);
            WriteVarToBuffer(raw, v, rows, cols, arrayCount, vals, varType);
        }

        return raw;
    }

    internal static float[] SynthesizeMatrixValues(
        string name,
        int rows,
        int cols,
        int arrayCount,
        float frameFactor = 0.0f)
    {
        var effRows = Math.Max(1, rows);
        var effCols = Math.Max(1, cols);
        var effCount = Math.Max(1, arrayCount);
        var elemScalars = effRows * effCols;
        var result = new float[elemScalars * effCount];

        var baseHash = 2166136261u;
        foreach (var c in name)
        {
            baseHash ^= c;
            baseHash *= 16777619u;
        }

        for (var a = 0; a < effCount; a++)
        {
            var h = baseHash ^ (uint)((a + 1) * 0x9E3779B9u);
            var s0 = 0.88f + (HashUnit(ref h) * 0.10f) + (0.02f * frameFactor);
            var s1 = 0.88f + (HashUnit(ref h) * 0.10f) - (0.02f * frameFactor);
            var s2 = 0.88f + (HashUnit(ref h) * 0.10f);
            var r01 = ((HashUnit(ref h) * 2f) - 1f) * 0.05f;
            var r02 = ((HashUnit(ref h) * 2f) - 1f) * 0.05f;
            var r12 = ((HashUnit(ref h) * 2f) - 1f) * 0.05f;
            var tx = (((HashUnit(ref h) * 2f) - 1f) * 0.05f) + (0.015f * frameFactor);
            var ty = (((HashUnit(ref h) * 2f) - 1f) * 0.05f) - (0.015f * frameFactor);
            var tz = ((HashUnit(ref h) * 2f) - 1f) * 0.05f;

            // Column-major 4x4 affine transform matching Unity's mObj convention:
            // row 0..2 = columns 0..2 with w=0, row 3 = translation column (tx, ty, tz, 1).
            float[] m4 =
            [
                s0,   r01, -r02, 0.0f,
               -r01,  s1,   r12, 0.0f,
                r02, -r12,  s2,  0.0f,
                tx,   ty,   tz,  1.0f,
            ];

            var dstBase = a * elemScalars;
            for (var r = 0; r < effRows; r++)
            {
                for (var c = 0; c < effCols; c++)
                {
                    var val = r < 4 && c < 4
                        ? m4[(r * 4) + c]
                        : r == c ? 1.0f : 0.0f;
                    result[dstBase + (r * effCols) + c] = val;
                }
            }
        }

        return result;
    }

    private static float HashUnit(ref uint h)
    {
        h ^= h >> 13;
        h *= 16777619u;
        h ^= h >> 15;
        return (h & 0xFFFFu) / 65535.0f;
    }

    public static bool UsesTransformMatrix(params CompiledStageBindings?[] stages)
    {
        foreach (var stage in stages)
        {
            if (stage is null)
                continue;

            foreach (var cb in stage.ConstantBuffers.Values)
            {
                foreach (var v in cb.Vars)
                {
                    if (v.Name is "unity_ObjectToWorld" or "unity_MatrixVP" or "UNITY_MATRIX_MVP" or
                        "glstate_matrix_mvp" or "unity_MatrixV" or "glstate_matrix_modelview0" or "UNITY_MATRIX_MV")
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    public static float[] MulColMajor(float[] a, float[] b)
    {
        // Column-major matrix M stored flat is the transpose of row-major Matrix4x4: (A * B)^T = B^T * A^T.
        var prod = Matrix4x4.Multiply(FromFlat(b), FromFlat(a));
        return ToFlat(prod);
    }

    public static float[] InvertColMajor(float[] m) =>
        Matrix4x4.Invert(FromFlat(m), out var inv) ? ToFlat(inv) : ToFlat(Matrix4x4.Identity);

    private static int ComputeVarByteSpan(ShaderVarBinding v)
    {
        var rows = Math.Max(1, v.Rows);
        var cols = Math.Max(1, v.Cols);
        var arrayCount = Math.Max(1, v.ArraySize);
        if (v.IsMatrix)
            return arrayCount * rows * 16;

        return v.ArraySize > 0
            ? ((arrayCount - 1) * 16) + (rows * cols * 4)
            : rows * cols * 4;
    }

    private static ShaderVariableType ResolveVarType(
        ShaderVarBinding v,
        StageReflectionInfo stageRefl,
        IReadOnlyDictionary<string, ShaderContractProperty> propHints)
    {
        if (stageRefl.VariableTypes.TryGetValue(v.Name, out var reflected))
            return reflected;

        if (v.DataType is { } dataType)
        {
            return dataType switch
            {
                UscShaderParamType.Int or UscShaderParamType.Short => ShaderVariableType.Int,
                UscShaderParamType.UInt => ShaderVariableType.UInt,
                UscShaderParamType.Bool => ShaderVariableType.Bool,
                _ => ShaderVariableType.Float,
            };
        }

        return propHints.TryGetValue(v.Name, out var prop) && prop.Type == 5
            ? ShaderVariableType.Int
            : ShaderVariableType.Float;
    }

    private static void WriteVarToBuffer(
        byte[] raw,
        ShaderVarBinding v,
        int rows,
        int cols,
        int arrayCount,
        float[] vals,
        ShaderVariableType varType)
    {
        var valIdx = 0;
        if (v.IsMatrix)
        {
            var matStride = rows * 16;
            for (var a = 0; a < arrayCount; a++)
            {
                var matBase = v.Offset + (a * matStride);
                for (var r = 0; r < rows; r++)
                {
                    var rowBase = matBase + (r * 16);
                    for (var c = 0; c < cols; c++)
                    {
                        WriteScalar(raw, rowBase + (c * 4), vals[valIdx % vals.Length], varType);
                        valIdx++;
                    }
                }
            }

            return;
        }

        var elemScalars = rows * cols;
        for (var a = 0; a < arrayCount; a++)
        {
            var elemBase = v.ArraySize > 0 ? v.Offset + (a * 16) : v.Offset;
            for (var i = 0; i < elemScalars; i++)
            {
                WriteScalar(raw, elemBase + (i * 4), vals[valIdx % vals.Length], varType);
                valIdx++;
            }
        }
    }

    private static void WriteScalar(byte[] raw, int off, float value, ShaderVariableType varType)
    {
        if (off < 0 || off + 4 > raw.Length)
            return;

        if (BindingValidator.IsSignedInt(varType))
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(off, 4), ToBoundedInt(value));
        else if (BindingValidator.IsUnsignedInt(varType))
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(off, 4), (uint)Math.Max(0, ToBoundedInt(value)));
        else if (varType == ShaderVariableType.Bool)
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(off, 4), value > 0.5f ? 1 : 0);
        else
            BinaryPrimitives.WriteSingleLittleEndian(raw.AsSpan(off, 4), value);
    }

    private static int ToBoundedInt(float value) =>
        value is >= 0f and <= 1f && Math.Abs(value - MathF.Round(value)) > 1e-3f
            ? (int)Math.Clamp(MathF.Round(value * 3f), 0f, 3f)
            : (int)Math.Clamp(MathF.Round(value), -4096f, 4096f);

    private static Matrix4x4 FromFlat(float[] m) =>
        new(
            m[0], m[1], m[2], m[3],
            m[4], m[5], m[6], m[7],
            m[8], m[9], m[10], m[11],
            m[12], m[13], m[14], m[15]);

    private static float[] ToFlat(Matrix4x4 m) =>
    [
        m.M11, m.M12, m.M13, m.M14,
        m.M21, m.M22, m.M23, m.M24,
        m.M31, m.M32, m.M33, m.M34,
        m.M41, m.M42, m.M43, m.M44,
    ];
}

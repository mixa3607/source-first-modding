using System.Numerics;
using Sfm.ShaderVerifier.Models;
using Sfm.UnityShaderCompiler;

namespace Sfm.ShaderVerifier.Warp;

public static class ProbeUniforms
{
    private static readonly double[] RangeFractions = [0.02, 0.25, 0.55, 0.85];

    public static Dictionary<string, float[]> BuildLogicalUniforms(
        int frame,
        IReadOnlyDictionary<string, ContractProperty> propHints,
        bool zeroFallback)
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
            if (h.Type == 3 && h.Def.Length >= 3)
            {
                var lo = Math.Min(h.Def[1], h.Def[2]);
                var hi = Math.Max(h.Def[1], h.Def[2]);
                // Huge ranges like Range(0, 1000000) for time/seed uniforms cause float32 ULP > 0.1 inside sin().
                if (hi - lo > 1000.0)
                    hi = lo + 100.0;
                var frac = zeroFallback ? 0.0 : RangeFractions[frame % RangeFractions.Length];
                var v = (float)(lo + ((hi - lo) * frac));
                if (!zeroFallback && Math.Abs(v) < 1e-4f)
                    v = 0.05f;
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
                var baseV = h.Def.Length > 0 && Math.Abs(h.Def[0]) > 1e-4 ? (float)h.Def[0] : 0.65f;
                var v = baseV * (0.8f + (0.15f * frame));
                env[h.Name] = [v, v, v, v];
            }
            else if (h.Type == 5)
            {
                var baseInt = h.Def.Length > 0 ? (int)Math.Round(h.Def[0]) : 1;
                var v = (float)(zeroFallback ? 0 : Math.Clamp(baseInt + (frame % 2), 0, 4));
                env[h.Name] = [v, v, v, v];
            }
            else if (h.Type == 4)
            {
                env[h.Name + "_ST"] = [1.0f + (0.1f * f), 1.0f - (0.05f * f), 0.05f * f, -0.04f * f];
                env[h.Name + "_TexelSize"] = [1.0f / 64f, 1.0f / 64f, 64.0f, 64.0f];
            }
        }

        return env;
    }

    public static float[] GetUniformValues(
        string name,
        int minLen,
        IReadOnlyDictionary<string, float[]> env,
        bool zeroFallback)
    {
        if (env.TryGetValue(name, out var found) && found.Length >= minLen)
            return found;
        if (name.EndsWith("_ST", StringComparison.Ordinal))
            return [1.0f, 1.0f, 0.0f, 0.0f];
        if (name.EndsWith("_TexelSize", StringComparison.Ordinal))
            return [1.0f / 64f, 1.0f / 64f, 64.0f, 64.0f];
        if (zeroFallback &&
            minLen <= 4 &&
            !name.StartsWith("unity_", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("glstate_", StringComparison.OrdinalIgnoreCase) &&
            !name.Contains("Light", StringComparison.OrdinalIgnoreCase))
        {
            return new float[Math.Max(4, minLen)];
        }

        var h = 2166136261u;
        foreach (var c in name)
        {
            h ^= c;
            h *= 16777619u;
        }

        var arr = new float[Math.Max(4, minLen)];
        for (var i = 0; i < arr.Length; i++)
        {
            h ^= (uint)(i + 1);
            h *= 16777619u;
            arr[i] = 0.2f + ((h & 0xFFFF) / 65535.0f * 0.7f);
        }

        return arr;
    }

    public static bool UsesTransformMatrix(CompiledStageBindings vsB)
    {
        foreach (var cb in vsB.ConstantBuffers.Values)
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

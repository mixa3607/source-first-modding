using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Commands.Reconstruction.Verification;

internal static class UnityKnownConstants
{
    public static void RecordPropertyConstants(string typeFull, string propName, CSharpFactsBag target)
    {
        switch (typeFull, propName)
        {
            case ("UnityEngine.Color", "gray") or ("UnityEngine.Color", "grey"):
                target.AddFloat(0.5f);
                break;
            case ("UnityEngine.Color", "yellow"):
                target.AddFloat(0.92156863f);
                target.AddFloat(0.015686275f);
                break;
            case ("UnityEngine.Mathf", "Epsilon"):
                target.AddFloat(1.17549435E-38f);
                target.AddFloat(1.401298E-45f);
                break;
            case ("UnityEngine.Mathf", "PI"):
                target.AddFloat(MathF.PI);
                break;
            case ("UnityEngine.Mathf", "Deg2Rad"):
                target.AddFloat(0.0174532924f);
                break;
            case ("UnityEngine.Mathf", "Rad2Deg"):
                target.AddFloat(57.29578f);
                break;
            case ("UnityEngine.Vector3", "normalized") or ("UnityEngine.Vector2", "normalized")
                or ("UnityEngine.Vector4", "normalized"):
                target.AddFloat(1E-05f);
                break;
            case ("UnityEngine.Bounds", "size") or ("UnityEngine.Bounds", "extents")
                or ("UnityEngine.Bounds", "min") or ("UnityEngine.Bounds", "max"):
                target.AddFloat(0.5f);
                target.AddFloat(2f);
                break;
            case ("UnityEngine.UI.CanvasScaler", "referenceResolution"):
                target.AddFloat(1E-05f);
                break;
        }
    }

    public static void RecordCallConstants(IInvocationOperation inv, CSharpFactsBag target)
    {
        var m = inv.TargetMethod;
        if (m.ContainingType is null)
            return;

        var tFull = RoslynReferenceLoader.FormatDotFullName(m.ContainingType);
        if ((tFull == "UnityEngine.Mathf" && m.Name is "Lerp" or "LerpUnclamped" or "InverseLerp") ||
            (tFull == "UnityEngine.Random" && m.Name == "Range"))
        {
            if (inv.Arguments.Length >= 2 &&
                TryGetFloatConst(inv.Arguments[0].Value, out var a) &&
                TryGetFloatConst(inv.Arguments[1].Value, out var b))
            {
                target.AddFloat((float)(b - a));
            }
        }

        RecordMethodConstants(m, target);
    }

    public static void RecordCtorConstants(IMethodSymbol ctor, CSharpFactsBag target)
    {
        if (ctor.ContainingType is { } ct &&
            RoslynReferenceLoader.FormatDotFullName(ct) == "UnityEngine.Bounds")
        {
            target.AddFloat(0.5f);
            target.AddFloat(2f);
        }
    }

    public static void RecordMethodConstants(IMethodSymbol m, CSharpFactsBag target)
    {
        if (m.ContainingType is null)
            return;

        var tFull = RoslynReferenceLoader.FormatDotFullName(m.ContainingType);
        if (tFull == "UnityEngine.Mathf")
        {
            switch (m.Name)
            {
                case "Approximately":
                    target.AddFloat(1E-06f);
                    target.AddFloat(8f);
                    break;
                case "SmoothDamp" or "SmoothDampAngle":
                    target.AddFloat(0.0001f);
                    target.AddFloat(2f);
                    target.AddFloat(0.48f);
                    target.AddFloat(0.235f);
                    break;
                case "Repeat" or "PingPong" or "DeltaAngle" or "LerpAngle" or "MoveTowardsAngle":
                    target.AddFloat(360f);
                    target.AddFloat(180f);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Vector3" || tFull == "UnityEngine.Vector2")
        {
            switch (m.Name)
            {
                case "Normalize" or "get_normalized":
                    target.AddFloat(1E-05f);
                    break;
                case "Angle" or "SignedAngle":
                    target.AddFloat(1E-15f);
                    target.AddFloat(57.29578f);
                    break;
                case "op_Equality" or "op_Inequality":
                    target.AddFloat(9.99999944E-11f);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Quaternion")
        {
            switch (m.Name)
            {
                case "op_Equality" or "op_Inequality":
                    target.AddFloat(0.999999f);
                    break;
                case "Angle":
                    target.AddFloat(57.29578f);
                    target.AddFloat(2f);
                    break;
                case "Euler":
                    target.AddFloat(0.0174532924f);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Color")
        {
            switch (m.Name)
            {
                case "HSVToRGB" or "RGBToHSV":
                    target.AddFloat(2f);
                    target.AddFloat(4f);
                    target.AddFloat(6f);
                    target.AddFloat(60f);
                    target.AddFloat(360f);
                    break;
                case "Lerp" or "LerpUnclamped":
                    target.AddFloat(0.92156863f - 1f);
                    target.AddFloat(0.015686275f - 1f);
                    break;
            }
        }
        else if (tFull == "UnityEngine.Bounds")
        {
            target.AddFloat(0.5f);
            target.AddFloat(2f);
        }
        else if (tFull == "UnityEngine.Splines.SplineUtility")
        {
            target.AddFloat(6f);
            target.AddFloat(1024f);
        }
    }

    private static bool TryGetFloatConst(IOperation op, out double value)
    {
        if (op.ConstantValue.HasValue && op.ConstantValue.Value is not null)
        {
            switch (op.ConstantValue.Value)
            {
                case float f: value = f; return true;
                case double d: value = d; return true;
                case int i: value = i; return true;
            }
        }

        value = 0;
        return false;
    }
}

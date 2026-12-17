using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Il2Cpp;

public static class Il2CppNameHelper
{
    public static bool TryParseNativeMethodName(string rawName, out string typeName, out string methodName)
    {
        var sep = rawName.IndexOf("$$", StringComparison.Ordinal);
        if (sep <= 0)
        {
            typeName = "";
            methodName = "";
            return false;
        }

        typeName = TypeNameHelper.StripGenericArgs(rawName[..sep]);
        methodName = TypeNameHelper.StripGenericArgs(rawName[(sep + 2)..]);

        // Strip IDA collision address suffixes such as Foo$$Bar_6447405072
        var us = methodName.LastIndexOf('_');
        if (us > 0 && long.TryParse(methodName[(us + 1)..], out _))
            methodName = methodName[..us];

        return true;
    }

    public static string MangleIl2CppName(string fullName) =>
        fullName.Replace('.', '_').Replace('+', '_');
}

using Microsoft.CodeAnalysis;
using Sfm.Tools.Services.Roslyn;

namespace Sfm.Tools.Services.Reconstruction.Verification;

internal sealed class OwnMemberAccessorIndex
{
    private readonly HashSet<(string TypeFull, string Name)> _autoPropGetters;
    private readonly HashSet<(string TypeFull, string Name)> _autoPropSetters;
    private readonly HashSet<(string TypeFull, string Name)> _events;

    private OwnMemberAccessorIndex(
        HashSet<(string TypeFull, string Name)> autoPropGetters,
        HashSet<(string TypeFull, string Name)> autoPropSetters,
        HashSet<(string TypeFull, string Name)> events)
    {
        _autoPropGetters = autoPropGetters;
        _autoPropSetters = autoPropSetters;
        _events = events;
    }

    public static OwnMemberAccessorIndex Build(IReadOnlyDictionary<string, INamedTypeSymbol> ownTypeTree)
    {
        var autoPropGetters = new HashSet<(string TypeFull, string Name)>();
        var autoPropSetters = new HashSet<(string TypeFull, string Name)>();
        var events = new HashSet<(string TypeFull, string Name)>();

        foreach (var (tFull, sym) in ownTypeTree)
        {
            foreach (var prop in sym.GetMembers().OfType<IPropertySymbol>())
            {
                if (RoslynSymbolHelper.FindBackingField(sym, prop) is not null)
                {
                    if (prop.GetMethod is not null) autoPropGetters.Add((tFull, prop.Name));
                    if (prop.SetMethod is not null) autoPropSetters.Add((tFull, prop.Name));
                }
            }

            foreach (var ev in sym.GetMembers().OfType<IEventSymbol>())
                events.Add((tFull, ev.Name));
        }

        return new OwnMemberAccessorIndex(autoPropGetters, autoPropSetters, events);
    }

    public bool IsWriteSatisfiedByAutoAccessor(
        string methodName,
        string logicalName,
        bool isBackingField,
        string ownerFull,
        string? declaringFull = null) =>
        (isBackingField && methodName == $"set_{logicalName}" && Contains(_autoPropSetters, ownerFull, declaringFull, logicalName)) ||
        ((methodName == $"add_{logicalName}" || methodName == $"remove_{logicalName}") &&
         Contains(_events, ownerFull, declaringFull, logicalName));

    public bool IsReadSatisfiedByAutoAccessor(
        string methodName,
        string logicalName,
        bool isBackingField,
        string ownerFull,
        string? declaringFull = null) =>
        (isBackingField && methodName == $"get_{logicalName}" && Contains(_autoPropGetters, ownerFull, declaringFull, logicalName)) ||
        ((methodName == $"add_{logicalName}" || methodName == $"remove_{logicalName}") &&
         Contains(_events, ownerFull, declaringFull, logicalName));

    private static bool Contains(
        HashSet<(string TypeFull, string Name)> set,
        string ownerFull,
        string? declaringFull,
        string logicalName) =>
        set.Contains((ownerFull, logicalName)) ||
        (declaringFull is not null && set.Contains((declaringFull, logicalName)));
}

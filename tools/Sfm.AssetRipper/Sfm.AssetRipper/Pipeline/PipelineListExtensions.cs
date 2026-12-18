using AssetRipper.Export.UnityProjects;
using AssetRipper.Processing;
using JetBrains.Annotations;

namespace Sfm.AssetRipper.Pipeline;

[UsedImplicitly(ImplicitUseTargetFlags.WithMembers)]
internal static class PipelineListExtensions
{
    public static void InsertBefore<TAnchor>(this List<IAssetProcessor> items, IAssetProcessor item)
        where TAnchor : class, IAssetProcessor =>
        InsertRelative<TAnchor, IAssetProcessor>(items, item, offset: 0);

    public static void InsertAfter<TAnchor>(this List<IAssetProcessor> items, IAssetProcessor item)
        where TAnchor : class, IAssetProcessor =>
        InsertRelative<TAnchor, IAssetProcessor>(items, item, offset: 1);

    public static void Replace<TTarget>(this List<IAssetProcessor> items, IAssetProcessor replacement)
        where TTarget : class, IAssetProcessor =>
        ReplaceItem<TTarget, IAssetProcessor>(items, replacement);

    public static void InsertBefore<TAnchor>(this List<IPostExporter> items, IPostExporter item)
        where TAnchor : class, IPostExporter =>
        InsertRelative<TAnchor, IPostExporter>(items, item, offset: 0);

    public static void InsertAfter<TAnchor>(this List<IPostExporter> items, IPostExporter item)
        where TAnchor : class, IPostExporter =>
        InsertRelative<TAnchor, IPostExporter>(items, item, offset: 1);

    public static void Replace<TTarget>(this List<IPostExporter> items, IPostExporter replacement)
        where TTarget : class, IPostExporter =>
        ReplaceItem<TTarget, IPostExporter>(items, replacement);

    private static void InsertRelative<TAnchor, TBase>(List<TBase> items, TBase item, int offset)
        where TAnchor : class
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is TAnchor)
            {
                items.Insert(i + offset, item);
                return;
            }
        }

        throw new InvalidOperationException($"Pipeline anchor of type '{typeof(TAnchor).Name}' was not found.");
    }

    private static void ReplaceItem<TTarget, TBase>(List<TBase> items, TBase replacement)
        where TTarget : class
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is TTarget)
            {
                items[i] = replacement;
                return;
            }
        }

        throw new InvalidOperationException($"Pipeline item of type '{typeof(TTarget).Name}' was not found.");
    }
}

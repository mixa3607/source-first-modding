using System.Reflection;
using System.Text;
using LibCpp2IL;
using LibCpp2IL.BinaryStructures;
using LibCpp2IL.Metadata;
using Sfm.Common.Services;

namespace Sfm.Il2Cpp.Services;

internal sealed class C99HeaderEmitter(Il2CppMetadata meta, Il2CppBinary bin, Il2CppTypeNamer namer)
{
    private readonly Il2CppMetadata _meta = meta;
    private readonly Il2CppBinary _bin = bin;
    private readonly Il2CppTypeNamer _namer = namer;
    private readonly int _ptrSize = bin.PointerSizeBytes;

    public void Emit(string path, ClassLayoutInfo layout)
    {
        FileOps.WriteAtomic(path, tempPath =>
        {
            using var sw = new StreamWriter(tempPath, false, FileOps.Utf8NoBom, 1 << 20);
            EmitToWriter(sw, layout);
        });
    }

    private void EmitToWriter(StreamWriter sw, ClassLayoutInfo layout)
    {
        sw.WriteLine(BuildBaseRuntimeHeader(layout.HeaderVariant));

        var orderedTypeDefs = new List<(int Idx, string CName, Il2CppTypeDefinition Td)>(_meta.typeDefs.Length);
        for (var i = 0; i < _meta.typeDefs.Length; i++)
        {
            var td = _meta.typeDefs[i];
            var cName = _namer.GetTypeDefCName(i);
            orderedTypeDefs.Add((i, cName, td));
            sw.WriteLine($"typedef struct {cName}_o {cName}_o;");
            sw.WriteLine($"typedef struct {cName}_c {cName}_c;");
            sw.WriteLine($"typedef struct {cName}_Fields {cName}_Fields;");
            sw.WriteLine($"typedef struct {cName}_StaticFields {cName}_StaticFields;");
            sw.WriteLine($"typedef struct {cName}_VTable {cName}_VTable;");
        }

        var genericList = new List<(string CName, Il2CppTypeDefinition Td, Il2CppType[]? Args)>();
        var seenGen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in _bin.AllTypes)
        {
            if (t.Type != Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                continue;
            if (!_namer.TryGetGenericClassCName(t.Data.GenericClass, out var gn))
                continue;
            var gc = t.GetGenericClass();
            var td = gc.TypeDefinition;
            if (!seenGen.Add(gn))
                continue;
            Il2CppType[]? classArgs = null;
            try
            {
                classArgs = gc.Context.ClassInst?.Types;
            }
            catch
            {
                // Ignore missing generic args
            }

            genericList.Add((gn, td, classArgs));
            sw.WriteLine($"typedef struct {gn}_o {gn}_o;");
            sw.WriteLine($"typedef struct {gn}_c {gn}_c;");
            sw.WriteLine($"typedef struct {gn}_Fields {gn}_Fields;");
            sw.WriteLine($"typedef struct {gn}_StaticFields {gn}_StaticFields;");
            sw.WriteLine($"typedef struct {gn}_VTable {gn}_VTable;");
        }

        foreach (var (_, cName, td) in orderedTypeDefs)
            _namer.RegisterArrayType($"{cName}_array", GetArrayElementCType(td, cName));

        foreach (var (gn, td, _) in genericList)
            _namer.RegisterArrayType($"{gn}_array", GetArrayElementCType(td, gn));

        foreach (var arrName in _namer.EmittedArrayTypes.Keys)
            sw.WriteLine($"typedef struct {arrName} {arrName};");
        sw.WriteLine();

        var allRecords = new Dictionary<string, (Il2CppTypeDefinition Td, Il2CppType[]? Args)>(StringComparer.Ordinal);
        var recordOrder = new List<string>(orderedTypeDefs.Count + genericList.Count);
        foreach (var (_, cName, td) in orderedTypeDefs)
        {
            if (allRecords.TryAdd(cName, (td, null)))
                recordOrder.Add(cName);
        }

        foreach (var (gn, td, args) in genericList)
        {
            if (allRecords.TryAdd(gn, (td, args)))
                recordOrder.Add(gn);
        }

        var emittedNames = new HashSet<string>(StringComparer.Ordinal);
        var visitingNames = new HashSet<string>(StringComparer.Ordinal);

        void EmitRecordRecursive(string name)
        {
            if (emittedNames.Contains(name))
                return;
            if (!allRecords.TryGetValue(name, out var entry))
                return;
            if (!visitingNames.Add(name))
                return;

            var (td, args) = entry;
            if (td.FieldInfos is { } fis)
            {
                foreach (var fi in fis)
                {
                    if ((fi.Attributes & FieldAttributes.Literal) != 0)
                        continue;
                    try
                    {
                        var (ft, _) = Il2CppTypeNamer.ResolveGenericVar(_bin.GetType(fi.Field.typeIndex), args);
                        if (ft.Type == Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE)
                        {
                            var ftd = ft.AsClass();
                            if (!ftd.IsEnumType)
                                EmitRecordRecursive(_namer.GetTypeDefCName(ftd.TypeIndex.Value));
                        }
                        else if (ft.Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                        {
                            var ftd = ft.GetGenericClass().TypeDefinition;
                            if (ftd is { IsValueType: true, IsEnumType: false } &&
                                _namer.TryGetGenericClassCName(ft.Data.GenericClass, out var fgn))
                            {
                                EmitRecordRecursive(fgn);
                            }
                        }
                    }
                    catch
                    {
                        // Ignore malformed field dependency
                    }
                }
            }

            visitingNames.Remove(name);
            emittedNames.Add(name);
            EmitSingleTypeDef(sw, name, td, args);
        }

        foreach (var name in recordOrder)
            EmitRecordRecursive(name);

        foreach (var (arrName, elemCType) in _namer.EmittedArrayTypes)
        {
            sw.WriteLine($"struct {arrName} {{");
            sw.WriteLine("  Il2CppObject obj;");
            sw.WriteLine("  Il2CppArrayBounds* bounds;");
            sw.WriteLine("  il2cpp_array_size_t max_length;");
            sw.WriteLine($"  {elemCType} m_Items[65535];");
            sw.WriteLine("};");
        }
    }

    private void EmitSingleTypeDef(
        StreamWriter sw,
        string cName,
        Il2CppTypeDefinition td,
        Il2CppType[]? genericTypeArgs)
    {
        var isValType = td.IsValueType;
        var baseStart = isValType ? 0 : 2 * _ptrSize;

        var instanceFields = new List<(int Offset, string Name, Il2CppType Type, string CType)>();
        var staticFields = new List<(int Offset, string Name, Il2CppType Type, string CType)>();
        CollectChainFields(td, instanceFields, staticFields, includeBaseChain: !isValType, genericTypeArgs);

        EmitExactOffsetStruct(sw, $"{cName}_Fields", instanceFields, baseStart);

        sw.WriteLine($"struct {cName}_o {{");
        if (!isValType)
        {
            sw.WriteLine($"  {cName}_c* klass;");
            sw.WriteLine("  void* monitor;");
        }

        sw.WriteLine($"  {cName}_Fields fields;");
        sw.WriteLine("};");

        EmitExactOffsetStruct(sw, $"{cName}_StaticFields", staticFields, 0);

        sw.WriteLine($"struct {cName}_VTable {{");
        var vtable = Array.Empty<MetadataUsage?>();
        try
        {
            vtable = td.VTable;
        }
        catch
        {
            // Keep empty vtable
        }

        if (vtable.Length == 0)
        {
            sw.WriteLine("  VirtualInvokeData _0_unused;");
        }
        else
        {
            var usedVNames = new HashSet<string>(StringComparer.Ordinal);
            for (var slot = 0; slot < vtable.Length; slot++)
            {
                var mName = "slot";
                var entry = vtable[slot];
                if (entry is not null)
                {
                    try
                    {
                        if (entry.Type == MetadataUsageType.MethodDef)
                            mName = entry.AsMethod().Name ?? "slot";
                        else if (entry.Type == MetadataUsageType.MethodRef)
                            mName = entry.AsGenericMethodRef().BaseMethod.Name ?? "slot";
                    }
                    catch
                    {
                        // Keep default slot name
                    }
                }

                var vField = $"_{slot}_{Il2CppTypeNamer.SanitizeIdent(mName)}";
                while (!usedVNames.Add(vField))
                    vField += "_";
                sw.WriteLine($"  VirtualInvokeData {vField};");
            }
        }

        sw.WriteLine("};");

        sw.WriteLine($"struct {cName}_c {{");
        sw.WriteLine("  Il2CppClass_1 _1;");
        sw.WriteLine($"  {cName}_StaticFields* static_fields;");
        sw.WriteLine("  Il2CppRGCTXData* rgctx_data;");
        sw.WriteLine("  Il2CppClass_2 _2;");
        sw.WriteLine($"  {cName}_VTable vtable;");
        sw.WriteLine("};");
    }

    private void CollectChainFields(
        Il2CppTypeDefinition td,
        List<(int Offset, string Name, Il2CppType Type, string CType)> instanceFields,
        List<(int Offset, string Name, Il2CppType Type, string CType)> staticFields,
        bool includeBaseChain,
        Il2CppType[]? genericTypeArgs)
    {
        var chain = new List<(Il2CppTypeDefinition Td, Il2CppType[]? Args)>();
        var seenTypes = new HashSet<int>();
        var cur = td;
        var curArgs = genericTypeArgs;

        while (seenTypes.Add(cur.TypeIndex.Value))
        {
            chain.Add((cur, curArgs));
            if (!includeBaseChain)
                break;
            try
            {
                var bt = cur.RawBaseType;
                if (bt is null)
                    break;
                if (bt.Type == Il2CppTypeEnum.IL2CPP_TYPE_CLASS)
                {
                    cur = bt.AsClass();
                    curArgs = null;
                }
                else if (bt.Type == Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST)
                {
                    var gc = bt.GetGenericClass();
                    cur = gc.TypeDefinition;
                    var rawArgs = gc.Context.ClassInst?.Types;
                    curArgs = rawArgs is not null && curArgs is not null
                        ? rawArgs.Select(a => Il2CppTypeNamer.ResolveGenericVar(a, curArgs).Type).ToArray()
                        : rawArgs;
                }
                else
                {
                    break;
                }
            }
            catch
            {
                break;
            }
        }

        chain.Reverse();

        foreach (var (t, levelArgs) in chain)
        {
            if (t.FieldInfos is not { } fis)
                continue;
            var isTarget = t.TypeIndex.Value == td.TypeIndex.Value;
            foreach (var fi in fis)
            {
                if ((fi.Attributes & FieldAttributes.Literal) != 0)
                    continue;
                var isStatic = (fi.Attributes & FieldAttributes.Static) != 0;
                if (isStatic && !isTarget)
                    continue;

                try
                {
                    var (ft, nextArgs) = Il2CppTypeNamer.ResolveGenericVar(_bin.GetType(fi.Field.typeIndex), levelArgs);
                    var fCType = _namer.ToCType(ft, isField: true, genericTypeArgs: nextArgs);
                    var fName = Il2CppTypeNamer.SanitizeIdent(fi.Field.Name ?? $"field_{Math.Max(0, fi.FieldOffset):x}");
                    if (isStatic)
                        staticFields.Add((fi.FieldOffset, fName, ft, fCType));
                    else
                        instanceFields.Add((fi.FieldOffset, fName, ft, fCType));
                }
                catch
                {
                    // Skip malformed field
                }
            }
        }
    }

    private void EmitExactOffsetStruct(
        StreamWriter sw,
        string structName,
        List<(int Offset, string Name, Il2CppType Type, string CType)> fields,
        int startOffset)
    {
        sw.WriteLine($"struct {structName} {{");
        if (fields.Count == 0)
        {
            sw.WriteLine("  uint8_t _empty;");
            sw.WriteLine("};");
            return;
        }

        var hasConcreteOffsets = startOffset > 0
            ? fields.Any(f => f.Offset >= startOffset)
            : (fields.Count == 1 ? fields[0].Offset >= 0 : fields.Any(f => f.Offset > 0));

        if (!hasConcreteOffsets)
        {
            var usedSeq = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, rawName, _, cType) in fields)
                sw.WriteLine($"  {cType} {NextUniqueName(usedSeq, rawName)};");

            sw.WriteLine("};");
            return;
        }

        var unknownBase = fields.Where(f => f.Offset < startOffset).ToList();
        var sorted = fields
            .Where(f => f.Offset >= startOffset)
            .OrderBy(f => f.Offset)
            .ToList();

        var cur = startOffset;
        var padIdx = 0;
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var emitted = 0;

        if (unknownBase.Count > 0 && sorted.Count > 0)
        {
            var limit = sorted[0].Offset;
            foreach (var (_, rawName, fType, cType) in unknownBase)
            {
                var estSize = _namer.EstimateSizeOfType(fType);
                var estAlign = Math.Max(1, _namer.EstimateAlignOfType(fType));
                var aligned = (cur + estAlign - 1) & ~(estAlign - 1);
                if (aligned + estSize > limit)
                    break;
                sw.WriteLine($"  {cType} {NextUniqueName(usedNames, rawName)};");
                cur = aligned + estSize;
                emitted++;
            }
        }

        for (var i = 0; i < sorted.Count; i++)
        {
            var (off, rawName, fType, cType) = sorted[i];
            if (off < cur)
                continue;

            if (off > cur)
                sw.WriteLine($"  uint8_t _pad_{padIdx++}[{off - cur}];");

            var fName = NextUniqueName(usedNames, rawName);

            var estSize = _namer.EstimateSizeOfType(fType);
            var estAlign = _namer.EstimateAlignOfType(fType);

            int? nextOff = null;
            for (var j = i + 1; j < sorted.Count; j++)
            {
                if (sorted[j].Offset > off)
                {
                    nextOff = sorted[j].Offset;
                    break;
                }
            }

            var misaligned = estAlign > 1 && off % estAlign != 0;
            var wouldOverflowNext = nextOff.HasValue && off + estSize > nextOff.Value;

            if (misaligned || wouldOverflowNext)
            {
                var safeBytes = nextOff.HasValue ? Math.Max(1, nextOff.Value - off) : Math.Max(1, estSize);
                sw.WriteLine($"  uint8_t {fName}[{safeBytes}];");
                cur = off + safeBytes;
            }
            else
            {
                sw.WriteLine($"  {cType} {fName};");
                cur = off + estSize;
            }

            emitted++;
        }

        if (emitted == 0)
            sw.WriteLine("  uint8_t _empty;");
        sw.WriteLine("};");
    }

    private string GetArrayElementCType(Il2CppTypeDefinition td, string cName) =>
        td.IsValueType
            ? (td.IsEnumType ? _namer.ToValueTypeCType(td) : $"{cName}_o")
            : $"{cName}_o*";

    private static string NextUniqueName(HashSet<string> used, string rawName)
    {
        var name = rawName;
        var dup = 1;
        while (!used.Add(name))
            name = $"{rawName}_{dup++}";
        return name;
    }

    private static string BuildBaseRuntimeHeader(string variant)
    {
        var sb = new StringBuilder();
        sb.AppendLine("""
            typedef signed char int8_t;
            typedef unsigned char uint8_t;
            typedef short int16_t;
            typedef unsigned short uint16_t;
            typedef int int32_t;
            typedef unsigned int uint32_t;
            typedef long long int64_t;
            typedef unsigned long long uint64_t;
            typedef long long intptr_t;
            typedef unsigned long long uintptr_t;
            typedef unsigned long long size_t;
            typedef uint8_t bool;

            typedef void* Il2CppMethodPointer;
            typedef void* InvokerMethod;
            typedef void* Il2CppMetadataTypeHandle;
            typedef void* Il2CppMetadataGenericContainerHandle;
            typedef void* Il2CppMetadataMethodDefinitionHandle;
            typedef uintptr_t il2cpp_array_size_t;
            typedef int32_t il2cpp_array_lower_bound_t;

            typedef struct Il2CppClass Il2CppClass;
            typedef struct MethodInfo MethodInfo;
            typedef struct Il2CppType Il2CppType;
            typedef struct Il2CppObject Il2CppObject;
            typedef struct VirtualInvokeData VirtualInvokeData;
            typedef struct Il2CppArrayBounds Il2CppArrayBounds;
            typedef struct Il2CppRuntimeInterfaceOffsetPair Il2CppRuntimeInterfaceOffsetPair;
            typedef struct Il2CppRuntimeInterfaceData Il2CppRuntimeInterfaceData;
            typedef struct Il2CppImage Il2CppImage;
            typedef struct FieldInfo FieldInfo;
            typedef struct EventInfo EventInfo;
            typedef struct PropertyInfo PropertyInfo;
            typedef struct Il2CppInteropData Il2CppInteropData;
            typedef struct Il2CppGenericClass Il2CppGenericClass;
            typedef struct Il2CppGenericMethod Il2CppGenericMethod;
            typedef union Il2CppRGCTXData Il2CppRGCTXData;
            typedef struct Il2CppClass_1 Il2CppClass_1;
            typedef struct Il2CppClass_2 Il2CppClass_2;

            struct VirtualInvokeData {
              Il2CppMethodPointer methodPtr;
              const MethodInfo* method;
            };

            struct Il2CppType {
              void* data;
              uint32_t bits;
            };

            struct Il2CppObject {
              Il2CppClass* klass;
              void* monitor;
            };

            union Il2CppRGCTXData {
              void* rgctxDataDummy;
              const MethodInfo* method;
              const Il2CppType* type;
              Il2CppClass* klass;
            };

            struct Il2CppRuntimeInterfaceOffsetPair {
              Il2CppClass* interfaceType;
              int32_t offset;
            };

            struct Il2CppRuntimeInterfaceData {
              Il2CppClass* interfaceType;
              int32_t offset;
              int32_t depth;
            };

            struct Il2CppArrayBounds {
              il2cpp_array_size_t length;
              il2cpp_array_lower_bound_t lower_bound;
            };
            """);

        if (variant == "v108+")
        {
            sb.AppendLine("""
                struct MethodInfo {
                  Il2CppMethodPointer methodPointer;
                  Il2CppMethodPointer virtualMethodPointer;
                  InvokerMethod invoker_method;
                  const char* name;
                  Il2CppClass* klass;
                  const Il2CppType* return_type;
                  const Il2CppType** parameters;
                  const Il2CppRGCTXData* rgctx_data;
                  const void* genericMethod;
                  uint32_t token;
                  uint16_t flags;
                  uint16_t iflags;
                  uint16_t slot;
                  uint8_t parameters_count;
                  uint8_t bitflags;
                };

                struct Il2CppClass_1 {
                  const Il2CppImage* image;
                  void* gc_desc;
                  const char* name;
                  const char* namespaze;
                  Il2CppType byval_arg;
                  Il2CppType this_arg;
                  Il2CppClass* element_class;
                  Il2CppClass* castClass;
                  Il2CppClass* declaringType;
                  Il2CppClass* parent;
                  Il2CppGenericClass* generic_class;
                  Il2CppMetadataTypeHandle typeMetadataHandle;
                  const Il2CppInteropData* interopData;
                  Il2CppClass* klass;
                  FieldInfo* fields;
                  const MethodInfo** methods;
                  Il2CppRuntimeInterfaceData* interfaces;
                };

                struct Il2CppClass_2 {
                  Il2CppClass** typeHierarchy;
                  const void* events;
                  const void* properties;
                  const void* nestedTypes;
                  void* unity_user_data;
                  uint32_t initializationExceptionGCHandle;
                  uint32_t cctor_started;
                  uint32_t cctor_finished_or_no_cctor;
                  uint32_t _cctor_pad;
                  size_t cctor_thread;
                  Il2CppMetadataGenericContainerHandle genericContainerHandle;
                  uint32_t instance_size;
                  uint32_t stack_slot_size;
                  uint32_t actualSize;
                  uint32_t element_size;
                  int32_t native_size;
                  uint32_t static_fields_size;
                  uint32_t thread_static_fields_size;
                  int32_t thread_static_fields_offset;
                  uint32_t flags;
                  uint32_t token;
                  uint16_t method_count;
                  uint16_t property_count;
                  uint16_t field_count;
                  uint16_t event_count;
                  uint16_t nested_type_count;
                  uint16_t vtable_count;
                  uint16_t interfaces_count;
                  uint16_t interface_offsets_count;
                  uint8_t typeHierarchyDepth;
                  uint8_t genericRecursionDepth;
                  uint8_t rank;
                  uint8_t minimumAlignment;
                  uint8_t packingSize;
                  uint8_t bitflags1;
                  uint8_t bitflags2;
                  uint8_t bitflags3;
                };
                """);
        }
        else if (variant == "v29")
        {
            sb.AppendLine("""
                struct MethodInfo {
                  Il2CppMethodPointer methodPointer;
                  Il2CppMethodPointer virtualMethodPointer;
                  InvokerMethod invoker_method;
                  const char* name;
                  Il2CppClass* klass;
                  const Il2CppType* return_type;
                  const Il2CppType** parameters;
                  const Il2CppRGCTXData* rgctx_data;
                  const void* genericMethod;
                  uint32_t token;
                  uint16_t flags;
                  uint16_t iflags;
                  uint16_t slot;
                  uint8_t parameters_count;
                  uint8_t bitflags;
                };

                struct Il2CppClass_1 {
                  const Il2CppImage* image;
                  void* gc_desc;
                  const char* name;
                  const char* namespaze;
                  Il2CppType byval_arg;
                  Il2CppType this_arg;
                  Il2CppClass* element_class;
                  Il2CppClass* castClass;
                  Il2CppClass* declaringType;
                  Il2CppClass* parent;
                  Il2CppGenericClass* generic_class;
                  Il2CppMetadataTypeHandle typeMetadataHandle;
                  const Il2CppInteropData* interopData;
                  Il2CppClass* klass;
                  FieldInfo* fields;
                  const EventInfo* events;
                  const PropertyInfo* properties;
                  const MethodInfo** methods;
                  Il2CppClass** nestedTypes;
                  Il2CppClass** implementedInterfaces;
                  Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
                };

                struct Il2CppClass_2 {
                  Il2CppClass** typeHierarchy;
                  void* unity_user_data;
                  uint32_t initializationExceptionGCHandle;
                  uint32_t cctor_started;
                  uint32_t cctor_finished_or_no_cctor;
                  uint32_t _cctor_pad;
                  size_t cctor_thread;
                  Il2CppMetadataGenericContainerHandle genericContainerHandle;
                  uint32_t instance_size;
                  uint32_t stack_slot_size;
                  uint32_t actualSize;
                  uint32_t element_size;
                  int32_t native_size;
                  uint32_t static_fields_size;
                  uint32_t thread_static_fields_size;
                  int32_t thread_static_fields_offset;
                  uint32_t flags;
                  uint32_t token;
                  uint16_t method_count;
                  uint16_t property_count;
                  uint16_t field_count;
                  uint16_t event_count;
                  uint16_t nested_type_count;
                  uint16_t vtable_count;
                  uint16_t interfaces_count;
                  uint16_t interface_offsets_count;
                  uint8_t typeHierarchyDepth;
                  uint8_t genericRecursionDepth;
                  uint8_t rank;
                  uint8_t minimumAlignment;
                  uint8_t packingSize;
                  uint8_t bitflags1;
                  uint8_t bitflags2;
                };
                """);
        }
        else
        {
            sb.AppendLine("""
                struct MethodInfo {
                  Il2CppMethodPointer methodPointer;
                  InvokerMethod invoker_method;
                  const char* name;
                  Il2CppClass* klass;
                  const Il2CppType* return_type;
                  const void* parameters;
                  const Il2CppRGCTXData* rgctx_data;
                  const void* genericMethod;
                  uint32_t token;
                  uint16_t flags;
                  uint16_t iflags;
                  uint16_t slot;
                  uint8_t parameters_count;
                  uint8_t bitflags;
                };

                struct Il2CppClass_1 {
                  const Il2CppImage* image;
                  void* gc_desc;
                  const char* name;
                  const char* namespaze;
                  Il2CppType byval_arg;
                  Il2CppType this_arg;
                  Il2CppClass* element_class;
                  Il2CppClass* castClass;
                  Il2CppClass* declaringType;
                  Il2CppClass* parent;
                  Il2CppGenericClass* generic_class;
                  Il2CppMetadataTypeHandle typeMetadataHandle;
                  const Il2CppInteropData* interopData;
                  Il2CppClass* klass;
                  FieldInfo* fields;
                  const EventInfo* events;
                  const PropertyInfo* properties;
                  const MethodInfo** methods;
                  Il2CppClass** nestedTypes;
                  Il2CppClass** implementedInterfaces;
                  Il2CppRuntimeInterfaceOffsetPair* interfaceOffsets;
                };

                struct Il2CppClass_2 {
                  Il2CppClass** typeHierarchy;
                  void* unity_user_data;
                  uint32_t initializationExceptionGCHandle;
                  uint32_t cctor_started;
                  uint32_t cctor_finished;
                  uint32_t _cctor_pad;
                  size_t cctor_thread;
                  Il2CppMetadataGenericContainerHandle genericContainerHandle;
                  uint32_t instance_size;
                  uint32_t actualSize;
                  uint32_t element_size;
                  int32_t native_size;
                  uint32_t static_fields_size;
                  uint32_t thread_static_fields_size;
                  int32_t thread_static_fields_offset;
                  uint32_t flags;
                  uint32_t token;
                  uint16_t method_count;
                  uint16_t property_count;
                  uint16_t field_count;
                  uint16_t event_count;
                  uint16_t nested_type_count;
                  uint16_t vtable_count;
                  uint16_t interfaces_count;
                  uint16_t interface_offsets_count;
                  uint8_t typeHierarchyDepth;
                  uint8_t genericRecursionDepth;
                  uint8_t rank;
                  uint8_t minimumAlignment;
                  uint8_t naturalAligment;
                  uint8_t packingSize;
                  uint8_t bitflags1;
                  uint8_t bitflags2;
                };
                """);
        }

        sb.AppendLine("""

            struct Il2CppClass {
              Il2CppClass_1 _1;
              void* static_fields;
              Il2CppRGCTXData* rgctx_data;
              Il2CppClass_2 _2;
              VirtualInvokeData vtable[255];
            };
            """);
        return sb.ToString();
    }
}

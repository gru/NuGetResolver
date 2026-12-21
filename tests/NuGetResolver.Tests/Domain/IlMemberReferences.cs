using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace NuGetResolver.Tests.Domain;

/// <summary>
/// Сканирует IL тел методов заданного namespace или заданного типа сборки и перечисляет внешние члены и типы, на
/// которые эти тела ссылаются: вызовы (в том числе статических фасадов вроде <c>File.Exists</c>), поля, конструкторы,
/// типы-операнды, локальные переменные, аргументы generic-инстанцирований и P/Invoke.
/// </summary>
/// <remarks>
/// <para>Отражение по сигнатурам членов типа (параметры, возвращаемые типы, поля, свойства) не видит обращений
/// внутри тел методов — а именно там прячется «скрытый» I/O, часы и ожидание. Тела читаются через
/// <see cref="MetadataReader"/>: декодируются операнды токенов IL и сигнатуры членов.</para>
/// <para>Ограничение: атрибуты не читаются; аргументы generic-типов, встречающиеся только в сигнатурах
/// атрибутов, не учитываются.</para>
/// </remarks>
internal static class IlMemberReferences
{
    private static readonly IReadOnlyDictionary<ushort, OpCode> OpCodeTable = BuildOpCodeTable();

    /// <summary>
    /// Все члены («Тип::Член»), типы («Namespace.Тип») и импорты P/Invoke («Тип::Член (P/Invoke)»), на которые
    /// ссылаются тела методов типов namespace <paramref name="rootNamespace"/>, в ординальном порядке.
    /// </summary>
    public static IReadOnlyList<string> OfNamespace(Assembly assembly, string rootNamespace) =>
        Of(assembly, (reader, handle) => IsInNamespace(reader, handle, rootNamespace));

    /// <summary>
    /// То же для одного типа сборки (<paramref name="fullTypeName"/> — с namespace, вложенные — через «+») и
    /// вложенных в него типов, например сгенерированных компилятором замыканий.
    /// </summary>
    public static IReadOnlyList<string> OfType(Assembly assembly, string fullTypeName) =>
        Of(assembly, (reader, handle) =>
        {
            var name = TypeName(reader, handle);
            return name == fullTypeName || name.StartsWith(fullTypeName + "+", StringComparison.Ordinal);
        });

    private static IReadOnlyList<string> Of(Assembly assembly, Func<MetadataReader, TypeDefinitionHandle, bool> isTarget)
    {
        using var stream = File.OpenRead(assembly.Location);
        using var peReader = new PEReader(stream);
        var reader = peReader.GetMetadataReader();
        var collector = new TypeNameCollector();
        var result = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var typeHandle in reader.TypeDefinitions)
        {
            if (!isTarget(reader, typeHandle))
            {
                continue;
            }

            var type = reader.GetTypeDefinition(typeHandle);
            foreach (var methodHandle in type.GetMethods())
            {
                var method = reader.GetMethodDefinition(methodHandle);
                var owner = TypeName(reader, typeHandle);
                var name = reader.GetString(method.Name);

                if (!method.GetImport().Name.IsNil)
                {
                    result.Add($"{owner}::{name} (P/Invoke)");
                }

                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var body = peReader.GetMethodBody(method.RelativeVirtualAddress);

                // Типы локальных переменных метода находятся в отдельной сигнатуре, а не в токенах IL.
                if (!body.LocalSignature.IsNil)
                {
                    foreach (var local in reader.GetStandaloneSignature(body.LocalSignature).DecodeLocalSignature(collector, null!))
                    {
                        collector.Add(local);
                    }
                }

                foreach (var token in Tokens(body.GetILBytes()!))
                {
                    Describe(reader, MetadataTokens.EntityHandle(token), collector, result);
                }
            }
        }

        result.UnionWith(collector.Types);

        return [.. result];
    }

    private static bool IsInNamespace(MetadataReader reader, TypeDefinitionHandle handle, string rootNamespace)
    {
        var current = reader.GetTypeDefinition(handle);
        while (!current.GetDeclaringType().IsNil)
        {
            current = reader.GetTypeDefinition(current.GetDeclaringType());
        }

        return reader.GetString(current.Namespace) == rootNamespace;
    }

    private static void Describe(MetadataReader reader, EntityHandle handle, TypeNameCollector collector, ISet<string> result)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeReference:
                result.Add(TypeName(reader, reader.GetTypeReference((TypeReferenceHandle)handle)));
                break;

            case HandleKind.TypeDefinition:
                result.Add(TypeName(reader, (TypeDefinitionHandle)handle));
                break;

            case HandleKind.TypeSpecification:
                reader.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(collector, null!);
                break;

            case HandleKind.FieldDefinition:
                var field = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
                var fieldOwner = TypeName(reader, field.GetDeclaringType());
                field.DecodeSignature(collector, null!);
                result.Add($"{fieldOwner}::{reader.GetString(field.Name)}");
                break;

            case HandleKind.MethodDefinition:
                var definition = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                result.Add($"{TypeName(reader, definition.GetDeclaringType())}::{reader.GetString(definition.Name)}");
                break;

            case HandleKind.MemberReference:
                // Ссылка может быть и на метод, и на поле (string.Empty, DateTimeOffset.MinValue): вид задаёт
                // первый байт сигнатуры, декодаторы у них разные.
                var reference = reader.GetMemberReference((MemberReferenceHandle)handle);
                var parent = ParentTypeName(reader, reference.Parent, collector);
                if (new SignatureHeader(reader.GetBlobBytes(reference.Signature)[0]).Kind == SignatureKind.Field)
                {
                    reference.DecodeFieldSignature(collector, null!);
                }
                else
                {
                    reference.DecodeMethodSignature(collector, null!);
                }

                result.Add($"{parent}::{reader.GetString(reference.Name)}");
                break;

            case HandleKind.MethodSpecification:
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                foreach (var argument in specification.DecodeSignature(collector, null!))
                {
                    collector.Add(argument);
                }

                Describe(reader, specification.Method, collector, result);
                break;

            case HandleKind.StandaloneSignature:
                var standalone = reader.GetStandaloneSignature((StandaloneSignatureHandle)handle);
                if (standalone.GetKind() == StandaloneSignatureKind.LocalVariables)
                {
                    foreach (var local in standalone.DecodeLocalSignature(collector, null!))
                    {
                        collector.Add(local);
                    }
                }

                break;
        }
    }

    private static string ParentTypeName(MetadataReader reader, EntityHandle parent, TypeNameCollector collector) => parent.Kind switch
    {
        HandleKind.TypeReference => TypeName(reader, reader.GetTypeReference((TypeReferenceHandle)parent)),
        HandleKind.TypeDefinition => TypeName(reader, (TypeDefinitionHandle)parent),
        HandleKind.TypeSpecification => reader.GetTypeSpecification((TypeSpecificationHandle)parent).DecodeSignature(collector, null!),
        HandleKind.MethodDefinition => TypeName(reader, reader.GetMethodDefinition((MethodDefinitionHandle)parent).GetDeclaringType()),
        HandleKind.MemberReference => ParentTypeName(reader, reader.GetMemberReference((MemberReferenceHandle)parent).Parent, collector),
        _ => "?",
    };

    private static string TypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var definition = reader.GetTypeDefinition(handle);
        var name = reader.GetString(definition.Name);
        if (!definition.GetDeclaringType().IsNil)
        {
            return $"{TypeName(reader, definition.GetDeclaringType())}+{name}";
        }

        var ns = reader.GetString(definition.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    private static string TypeName(MetadataReader reader, TypeReference reference)
    {
        var name = reader.GetString(reference.Name);
        if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            return $"{TypeName(reader, reader.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope))}+{name}";
        }

        var ns = reader.GetString(reference.Namespace);
        return ns.Length == 0 ? name : $"{ns}.{name}";
    }

    /// <summary>Токены всех операндов-ссылок в байтах IL метода (пропускаются литералы и переходы).</summary>
    private static IEnumerable<int> Tokens(byte[] il)
    {
        var position = 0;
        while (position < il.Length)
        {
            ushort value = il[position++];
            if (value == 0xFE)
            {
                value = (ushort)(0xFE00 | il[position++]);
            }

            switch (OpCodeTable[value].OperandType)
            {
                case OperandType.InlineNone:
                    break;

                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    position += 1;
                    break;

                case OperandType.InlineVar:
                    position += 2;
                    break;

                case OperandType.InlineBrTarget:
                case OperandType.InlineI:
                case OperandType.InlineString:
                    position += 4;
                    break;

                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineSig:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                    yield return BitConverter.ToInt32(il, position);
                    position += 4;
                    break;

                case OperandType.ShortInlineR:
                    position += 4;
                    break;

                case OperandType.InlineI8:
                case OperandType.InlineR:
                    position += 8;
                    break;

                case OperandType.InlineSwitch:
                    position += 4 + (4 * BitConverter.ToInt32(il, position));
                    break;
            }
        }
    }

    private static IReadOnlyDictionary<ushort, OpCode> BuildOpCodeTable() =>
        typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.FieldType == typeof(OpCode))
            .Select(static field => (OpCode)field.GetValue(null)!)
            .ToDictionary(static opCode => unchecked((ushort)opCode.Value));

    /// <summary>
    /// Проводник по сигнатурам: превращает каждый встреченный тип в его имя и запоминает его. Контекст generic-
    /// аргументов не нужен — параметры-заполнители («!0», «!!0») получают условные имена.
    /// </summary>
    private sealed class TypeNameCollector : ISignatureTypeProvider<string, object>
    {
        public HashSet<string> Types { get; } = new(StringComparer.Ordinal);

        public string Add(string name)
        {
            Types.Add(name);
            return name;
        }

        public string GetArrayType(string elementType, ArrayShape shape) => elementType;

        public string GetByReferenceType(string elementType) => elementType;

        public string GetFunctionPointerType(MethodSignature<string> signature) => "function pointer";

        public string GetGenericArgument(string genericArgument) => genericArgument;

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            foreach (var argument in typeArguments)
            {
                Add(argument);
            }

            return genericType;
        }

        public string GetGenericMethodParameter(object genericContext, int index) => $"!!{index}";

        public string GetGenericTypeParameter(object genericContext, int index) => $"!{index}";

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;

        public string GetPinnedType(string elementType) => elementType;

        public string GetPointerType(string elementType) => elementType;

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSZArrayType(string elementType) => elementType;

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => Add(TypeName(reader, handle));

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => Add(TypeName(reader, reader.GetTypeReference(handle)));

        public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }
}

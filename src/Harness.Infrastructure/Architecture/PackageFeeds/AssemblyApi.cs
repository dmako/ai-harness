using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Harness.Infrastructure.Architecture.PackageFeeds;

/// <summary>A public type of an assembly: its kind (class, record, struct, record struct, interface, enum, delegate).</summary>
public sealed record PublicType(
    string Kind,
    string Name,
    string Namespace,
    string Assembly,
    string Summary,
    TypeDefinitionHandle Handle
)
{
    /// <summary>The namespace-qualified name, generic parameters written as C# does (List&lt;T&gt;).</summary>
    public string QualifiedName => Namespace.Length > 0 ? Namespace + "." + Name : Name;
}

/// <summary>
/// The public API of an assembly read from its metadata with System.Reflection.Metadata: nothing is loaded or run, so
/// it works in the Native AOT build and on assemblies of any target framework. Types visible outside the assembly
/// (public, and public or protected nested types of those) and their public and protected members, written as C#
/// declarations; the XML documentation beside the assembly adds summaries when the package has it.
/// </summary>
public sealed class AssemblyApi : IDisposable
{
    private static readonly char[] Blanks = ['\n', '\r', '\t', ' '];

    private readonly PEReader _pe;
    private readonly MetadataReader _reader;
    private readonly Dictionary<string, string> _docs;

    private AssemblyApi(PEReader pe, string name, Dictionary<string, string> docs)
    {
        _pe = pe;
        _reader = pe.GetMetadataReader();
        Name = name;
        _docs = docs;
    }

    /// <summary>The assembly's file name.</summary>
    public string Name { get; }

    /// <summary>The assembly in these bytes, or null when they hold no .NET metadata.</summary>
    public static AssemblyApi? Read(string name, byte[] content, string? documentation = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var pe = new PEReader(ImmutableArray.Create(content));
        try
        {
            if (!pe.HasMetadata)
            {
                pe.Dispose();
                return null;
            }

            _ = pe.GetMetadataReader();
            return new(pe, name, Documentation(documentation));
        }
        catch (Exception error) when (error is BadImageFormatException or InvalidOperationException)
        {
            pe.Dispose();
            return null;
        }
    }

    public void Dispose() => _pe.Dispose();

    /// <summary>The types visible outside the assembly, by qualified name.</summary>
    public IReadOnlyList<PublicType> Types()
    {
        List<PublicType> types = [];
        foreach (var handle in _reader.TypeDefinitions)
        {
            var type = _reader.GetTypeDefinition(handle);
            var name = _reader.GetString(type.Name);
            if (!Visible(type) || name.Contains('<', StringComparison.Ordinal) || name is "<Module>")
            {
                continue;
            }

            types.Add(
                new(
                    Kind(handle),
                    TypeName(handle),
                    Namespace(handle),
                    Name,
                    _docs.GetValueOrDefault("T:" + DocName(handle), ""),
                    handle
                )
            );
        }

        return [.. types.OrderBy(type => type.QualifiedName, StringComparer.Ordinal)];
    }

    /// <summary>A type's declaration with its public and protected members, as C#.</summary>
    public string Definition(PublicType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        var definition = _reader.GetTypeDefinition(type.Handle);
        var context = new Generics(Parameters(definition.GetGenericParameters()), []);
        var text = new StringBuilder();
        text.Append("// ").Append(Name).Append('\n');
        if (type.Namespace.Length > 0)
        {
            text.Append("namespace ").Append(type.Namespace).Append(";\n\n");
        }

        Summary(text, type.Summary, "");
        Attributes(text, definition.GetCustomAttributes(), "");
        text.Append(Header(type, definition, context));
        if (type.Kind is "delegate")
        {
            return text.Append('\n').ToString();
        }

        text.Append("\n{\n");
        var members = type.Kind is "enum" ? EnumMembers(definition) : Members(type, definition, context);
        foreach (var member in members)
        {
            text.Append(member);
        }

        return text.Append("}\n").ToString();
    }

    private bool Visible(TypeDefinition type)
    {
        var visibility = type.Attributes & TypeAttributes.VisibilityMask;
        if (visibility is TypeAttributes.Public)
        {
            return true;
        }

        return visibility
                is TypeAttributes.NestedPublic
                    or TypeAttributes.NestedFamily
                    or TypeAttributes.NestedFamORAssem
            && Visible(_reader.GetTypeDefinition(type.GetDeclaringType()));
    }

    private string Kind(TypeDefinitionHandle handle)
    {
        var type = _reader.GetTypeDefinition(handle);
        if ((type.Attributes & TypeAttributes.Interface) != 0)
        {
            return "interface";
        }

        var methods = type.GetMethods()
            .Select(m => _reader.GetString(_reader.GetMethodDefinition(m).Name))
            .ToHashSet(StringComparer.Ordinal);
        return BaseName(type) switch
        {
            "System.Enum" => "enum",
            "System.MulticastDelegate" => "delegate",
            "System.ValueType" => methods.Contains("PrintMembers") ? "record struct" : "struct",
            _ => methods.Contains("<Clone>$") ? "record" : "class",
        };
    }

    private string BaseName(TypeDefinition type)
    {
        if (type.BaseType.IsNil)
        {
            return "";
        }

        return type.BaseType.Kind switch
        {
            HandleKind.TypeReference => Full(_reader.GetTypeReference((TypeReferenceHandle)type.BaseType)),
            HandleKind.TypeDefinition => Namespace((TypeDefinitionHandle)type.BaseType)
                + "."
                + _reader.GetString(_reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType).Name),
            _ => "",
        };
    }

    private string Full(TypeReference reference) =>
        reference.Namespace.IsNil
            ? _reader.GetString(reference.Name)
            : _reader.GetString(reference.Namespace) + "." + _reader.GetString(reference.Name);

    /// <summary>A type's namespace; a nested type's is its outermost type's.</summary>
    private string Namespace(TypeDefinitionHandle handle)
    {
        var type = _reader.GetTypeDefinition(handle);
        while (type.IsNested)
        {
            type = _reader.GetTypeDefinition(type.GetDeclaringType());
        }

        return _reader.GetString(type.Namespace);
    }

    /// <summary>A type's name within its namespace: Outer.Inner&lt;T&gt;, its own generic parameters only.</summary>
    private string TypeName(TypeDefinitionHandle handle)
    {
        var type = _reader.GetTypeDefinition(handle);
        var own = OwnName(type);
        return type.IsNested ? TypeName(type.GetDeclaringType()) + "." + own : own;
    }

    private string OwnName(TypeDefinition type)
    {
        var name = Plain(_reader.GetString(type.Name));
        var parameters = Parameters(type.GetGenericParameters());
        var inherited = type.IsNested
            ? _reader.GetTypeDefinition(type.GetDeclaringType()).GetGenericParameters().Count
            : 0;
        return parameters.Length > inherited ? name + "<" + string.Join(", ", parameters[inherited..]) + ">" : name;
    }

    /// <summary>The documentation id of a type (T:Namespace.Outer.Inner`1).</summary>
    private string DocName(TypeDefinitionHandle handle)
    {
        var type = _reader.GetTypeDefinition(handle);
        var name = _reader.GetString(type.Name);
        if (type.IsNested)
        {
            return DocName(type.GetDeclaringType()) + "." + name;
        }

        var space = _reader.GetString(type.Namespace);
        return space.Length > 0 ? space + "." + name : name;
    }

    private string[] Parameters(GenericParameterHandleCollection handles) =>
        [.. handles.Select(handle => _reader.GetString(_reader.GetGenericParameter(handle).Name))];

    private string Header(PublicType type, TypeDefinition definition, Generics context)
    {
        var attributes = definition.Attributes;
        var text = new StringBuilder(Access(attributes)).Append(' ');
        var bases = new List<string>();
        switch (type.Kind)
        {
            case "interface":
                text.Append("interface ");
                break;
            case "enum":
                text.Append("enum ");
                break;
            case "delegate":
                return text.Append(DelegateSignature(definition, context)).ToString();
            case "struct" or "record struct":
                if (HasAttribute(definition.GetCustomAttributes(), "IsReadOnlyAttribute"))
                {
                    text.Append("readonly ");
                }

                if (HasAttribute(definition.GetCustomAttributes(), "IsByRefLikeAttribute"))
                {
                    text.Append("ref ");
                }

                text.Append(type.Kind).Append(' ');
                break;
            default:
                if ((attributes & TypeAttributes.Abstract) != 0 && (attributes & TypeAttributes.Sealed) != 0)
                {
                    text.Append("static ");
                }
                else if ((attributes & TypeAttributes.Abstract) != 0)
                {
                    text.Append("abstract ");
                }
                else if ((attributes & TypeAttributes.Sealed) != 0)
                {
                    text.Append("sealed ");
                }

                text.Append(type.Kind).Append(' ');
                if (!definition.BaseType.IsNil && BaseName(definition) is not ("System.Object" or ""))
                {
                    bases.Add(Decode(definition.BaseType, context));
                }

                break;
        }

        text.Append(OwnName(definition));
        if (type.Kind is "enum")
        {
            var underlying = definition
                .GetFields()
                .Where(handle => (_reader.GetFieldDefinition(handle).Attributes & FieldAttributes.Static) == 0)
                .Select(handle => _reader.GetFieldDefinition(handle).DecodeSignature(Formatter.Instance, context))
                .FirstOrDefault();
            var kind = underlying ?? "int";
            return kind is "int" ? text.ToString() : text.Append(" : ").Append(kind).ToString();
        }

        bases.AddRange(
            definition
                .GetInterfaceImplementations()
                .Select(handle => _reader.GetInterfaceImplementation(handle).Interface)
                .Where(PublicInterface)
                .Select(handle => Decode(handle, context))
        );
        if (bases.Count > 0)
        {
            text.Append(" : ").Append(string.Join(", ", bases));
        }

        return text.Append(Constraints(definition.GetGenericParameters(), context)).ToString();
    }

    private bool PublicInterface(EntityHandle handle) =>
        handle.Kind is not HandleKind.TypeDefinition
        || Visible(_reader.GetTypeDefinition((TypeDefinitionHandle)handle));

    private string DelegateSignature(TypeDefinition definition, Generics context)
    {
        var invoke = definition
            .GetMethods()
            .Select(handle => _reader.GetMethodDefinition(handle))
            .FirstOrDefault(method => _reader.GetString(method.Name) is "Invoke");
        if (invoke.Name.IsNil)
        {
            return "delegate void " + OwnName(definition) + "()";
        }

        var signature = invoke.DecodeSignature(Formatter.Instance, context);
        return "delegate "
            + signature.ReturnType
            + " "
            + OwnName(definition)
            + "("
            + ParameterList(invoke, signature)
            + ");";
    }

    private IEnumerable<string> EnumMembers(TypeDefinition definition)
    {
        foreach (var field in definition.GetFields().Select(_reader.GetFieldDefinition))
        {
            if ((field.Attributes & FieldAttributes.Static) == 0)
            {
                continue;
            }

            var name = _reader.GetString(field.Name);
            var value = field.GetDefaultValue().IsNil ? "" : " = " + Constant(field.GetDefaultValue());
            yield return "    " + name + value + ",\n";
        }
    }

    private IEnumerable<string> Members(PublicType type, TypeDefinition definition, Generics context)
    {
        var interfaceType = type.Kind is "interface";
        var member = DocName(type.Handle);
        var accessors = new HashSet<MethodDefinitionHandle>();
        return FieldMembers(definition, member, context)
            .Concat(PropertyMembers(type, definition, member, interfaceType, context, accessors))
            .Concat(EventMembers(definition, member, interfaceType, context, accessors))
            .Concat(MethodMembers(type, definition, member, interfaceType, context, accessors))
            .Concat(NestedMembers(definition));
    }

    private IEnumerable<string> FieldMembers(TypeDefinition definition, string member, Generics context)
    {
        foreach (var field in definition.GetFields().Select(_reader.GetFieldDefinition))
        {
            if (
                !Exposed(field.Attributes & FieldAttributes.FieldAccessMask)
                || _reader.GetString(field.Name).Contains('<', StringComparison.Ordinal)
            )
            {
                continue;
            }

            var name = _reader.GetString(field.Name);
            var text = new StringBuilder();
            Summary(text, _docs.GetValueOrDefault("F:" + member + "." + name, ""), "    ");
            text.Append("    ").Append(FieldAccess(field.Attributes)).Append(' ');
            var constant = (field.Attributes & FieldAttributes.Literal) != 0;
            AppendFieldModifiers(text, field.Attributes, constant);
            text.Append(field.DecodeSignature(Formatter.Instance, context)).Append(' ').Append(name);
            if (constant && !field.GetDefaultValue().IsNil)
            {
                text.Append(" = ").Append(Constant(field.GetDefaultValue()));
            }

            yield return text.Append(";\n").ToString();
        }
    }

    private static void AppendFieldModifiers(StringBuilder text, FieldAttributes attributes, bool constant)
    {
        if (constant)
        {
            text.Append("const ");
            return;
        }

        text.Append((attributes & FieldAttributes.Static) != 0 ? "static " : "");
        text.Append((attributes & FieldAttributes.InitOnly) != 0 ? "readonly " : "");
    }

    /// <summary>The access and modifiers in front of a method-like member: nothing but static/abstract in an interface.</summary>
    private static void AppendMemberAccess(StringBuilder text, bool interfaceType, MethodDefinition shown)
    {
        if (!interfaceType)
        {
            text.Append(MethodAccess(shown.Attributes)).Append(' ').Append(Modifiers(shown));
        }
        else if ((shown.Attributes & MethodAttributes.Static) != 0)
        {
            text.Append("static ").Append((shown.Attributes & MethodAttributes.Abstract) != 0 ? "abstract " : "");
        }
    }

    private IEnumerable<string> PropertyMembers(
        PublicType type,
        TypeDefinition definition,
        string member,
        bool interfaceType,
        Generics context,
        HashSet<MethodDefinitionHandle> accessors
    )
    {
        foreach (var handle in definition.GetProperties())
        {
            var property = _reader.GetPropertyDefinition(handle);
            var methods = property.GetAccessors();
            accessors.Add(methods.Getter);
            accessors.Add(methods.Setter);
            var getter = Accessor(methods.Getter);
            var setter = Accessor(methods.Setter);
            var name = _reader.GetString(property.Name);
            if (
                getter is null && setter is null
                || type.Kind is "record" or "record struct" && name is "EqualityContract"
            )
            {
                continue;
            }

            var shown = getter ?? setter!.Value;
            var signature = property.DecodeSignature(Formatter.Instance, context);
            var text = new StringBuilder();
            Summary(text, _docs.GetValueOrDefault("P:" + member + "." + name, ""), "    ");
            text.Append("    ");
            AppendMemberAccess(text, interfaceType, shown);
            var indexer = signature.ParameterTypes.Length > 0;
            text.Append(Clean(signature.ReturnType)).Append(' ');
            text.Append(indexer ? "this[" + string.Join(", ", signature.ParameterTypes.Select(Clean)) + "]" : name);
            text.Append(" {");
            AppendAccessors(text, getter, setter, shown, context);
            yield return text.Append(" }\n").ToString();
        }
    }

    private static void AppendAccessors(
        StringBuilder text,
        MethodDefinition? getter,
        MethodDefinition? setter,
        MethodDefinition shown,
        Generics context
    )
    {
        if (getter is not null)
        {
            text.Append(Narrower(getter.Value, shown)).Append(" get;");
        }

        if (setter is not null)
        {
            var init = setter
                .Value.DecodeSignature(Formatter.Instance, context)
                .ReturnType.Contains(Formatter.InitMarker, StringComparison.Ordinal);
            text.Append(Narrower(setter.Value, shown)).Append(init ? " init;" : " set;");
        }
    }

    private IEnumerable<string> EventMembers(
        TypeDefinition definition,
        string member,
        bool interfaceType,
        Generics context,
        HashSet<MethodDefinitionHandle> accessors
    )
    {
        foreach (var handle in definition.GetEvents())
        {
            var @event = _reader.GetEventDefinition(handle);
            var methods = @event.GetAccessors();
            accessors.Add(methods.Adder);
            accessors.Add(methods.Remover);
            accessors.Add(methods.Raiser);
            if (Accessor(methods.Adder) is not { } adder)
            {
                continue;
            }

            var name = _reader.GetString(@event.Name);
            var text = new StringBuilder();
            Summary(text, _docs.GetValueOrDefault("E:" + member + "." + name, ""), "    ");
            text.Append("    ");
            if (!interfaceType)
            {
                text.Append(MethodAccess(adder.Attributes)).Append(' ').Append(Modifiers(adder));
            }

            yield return text.Append("event ")
                .Append(Decode(@event.Type, context))
                .Append(' ')
                .Append(name)
                .Append(";\n")
                .ToString();
        }
    }

    private static bool HiddenMethod(PublicType type, MethodDefinition method, string name) =>
        !Exposed((FieldAttributes)(int)(method.Attributes & MethodAttributes.MemberAccessMask))
        || name is ".cctor" or "Finalize" && method.GetParameters().Count is 0
        || name.Contains('<', StringComparison.Ordinal)
        || type.Kind is "record" or "record struct" && name is "PrintMembers" or "get_EqualityContract" or "<Clone>$";

    private IEnumerable<string> MethodMembers(
        PublicType type,
        TypeDefinition definition,
        string member,
        bool interfaceType,
        Generics context,
        HashSet<MethodDefinitionHandle> accessors
    )
    {
        var overloads = definition
            .GetMethods()
            .Select(handle => _reader.GetString(_reader.GetMethodDefinition(handle).Name))
            .GroupBy(name => name, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        foreach (var handle in definition.GetMethods())
        {
            if (accessors.Contains(handle))
            {
                continue;
            }

            var method = _reader.GetMethodDefinition(handle);
            var name = _reader.GetString(method.Name);
            if (HiddenMethod(type, method, name))
            {
                continue;
            }

            var methodContext = context with { Method = Parameters(method.GetGenericParameters()) };
            var signature = method.DecodeSignature(Formatter.Instance, methodContext);
            var text = new StringBuilder();
            if (overloads.GetValueOrDefault(name) is 1)
            {
                Summary(text, MethodSummary(member, name), "    ");
            }

            Attributes(text, method.GetCustomAttributes(), "    ");
            text.Append("    ");
            AppendMemberAccess(text, interfaceType, method);
            AppendMethodSignature(text, definition, method, name, signature, methodContext);
            yield return text.Append(";\n").ToString();
        }
    }

    private string MethodSummary(string member, string name)
    {
        var id = "M:" + member + "." + name.Replace('.', '#');
        var doc = _docs.FirstOrDefault(pair =>
            pair.Key == id
            || pair.Key.StartsWith(id + "(", StringComparison.Ordinal)
            || pair.Key.StartsWith(id + "`", StringComparison.Ordinal)
        );
        return doc.Value ?? "";
    }

    private void AppendMethodSignature(
        StringBuilder text,
        TypeDefinition definition,
        MethodDefinition method,
        string name,
        MethodSignature<string> signature,
        Generics methodContext
    )
    {
        var generic = methodContext.Method.Length > 0 ? "<" + string.Join(", ", methodContext.Method) + ">" : "";
        var parameters = ParameterList(method, signature);
        if (name is ".ctor")
        {
            text.Append(Plain(_reader.GetString(definition.Name))).Append('(').Append(parameters).Append(')');
            return;
        }

        if (name.StartsWith("op_", StringComparison.Ordinal) && (method.Attributes & MethodAttributes.SpecialName) != 0)
        {
            text.Append(Operator(name, Clean(signature.ReturnType))).Append('(').Append(parameters).Append(')');
            return;
        }

        text.Append(Clean(signature.ReturnType))
            .Append(' ')
            .Append(name)
            .Append(generic)
            .Append('(')
            .Append(parameters)
            .Append(')');
        text.Append(Constraints(method.GetGenericParameters(), methodContext));
    }

    private IEnumerable<string> NestedMembers(TypeDefinition definition)
    {
        foreach (var nested in definition.GetNestedTypes())
        {
            var inner = _reader.GetTypeDefinition(nested);
            if (Visible(inner) && !_reader.GetString(inner.Name).Contains('<', StringComparison.Ordinal))
            {
                yield return "    // nested: " + Kind(nested) + " " + TypeName(nested) + "\n";
            }
        }
    }

    /// <summary>An accessor the API shows (public or protected), else null.</summary>
    private MethodDefinition? Accessor(MethodDefinitionHandle handle)
    {
        if (handle.IsNil)
        {
            return null;
        }

        var method = _reader.GetMethodDefinition(handle);
        return Exposed((FieldAttributes)(int)(method.Attributes & MethodAttributes.MemberAccessMask)) ? method : null;
    }

    /// <summary>An accessor's own access when it is narrower than the property's ("protected" set).</summary>
    private static string Narrower(MethodDefinition accessor, MethodDefinition shown) =>
        (accessor.Attributes & MethodAttributes.MemberAccessMask)
        != (shown.Attributes & MethodAttributes.MemberAccessMask)
            ? " " + MethodAccess(accessor.Attributes)
            : "";

    private string ParameterList(MethodDefinition method, MethodSignature<string> signature)
    {
        var names = new string[signature.ParameterTypes.Length];
        var prefixes = new string[signature.ParameterTypes.Length];
        var defaults = new string[signature.ParameterTypes.Length];
        foreach (var handle in method.GetParameters())
        {
            var parameter = _reader.GetParameter(handle);
            var index = parameter.SequenceNumber - 1;
            if (index < 0 || index >= names.Length)
            {
                continue;
            }

            names[index] = _reader.GetString(parameter.Name);
            prefixes[index] = Prefix(parameter, signature.ParameterTypes[index]);
            defaults[index] = Default(parameter);
        }

        var extension = HasAttribute(method.GetCustomAttributes(), "ExtensionAttribute");
        return Joined(signature, names, prefixes, defaults, extension);
    }

    /// <summary>A parameter's modifier: params, out, in, or none (ref stays in its type).</summary>
    private string Prefix(Parameter parameter, string type)
    {
        var attributes = parameter.GetCustomAttributes();
        if (HasAttribute(attributes, "ParamArrayAttribute"))
        {
            return "params ";
        }

        if (!type.StartsWith("ref ", StringComparison.Ordinal))
        {
            return "";
        }

        if ((parameter.Attributes & ParameterAttributes.Out) != 0)
        {
            return "out ";
        }

        return HasAttribute(attributes, "IsReadOnlyAttribute") ? "in " : "";
    }

    /// <summary>A parameter's default value as its declaration writes it; empty for a required one.</summary>
    private string Default(Parameter parameter)
    {
        if ((parameter.Attributes & ParameterAttributes.HasDefault) != 0 && !parameter.GetDefaultValue().IsNil)
        {
            return " = " + Constant(parameter.GetDefaultValue());
        }

        return (parameter.Attributes & ParameterAttributes.Optional) != 0 ? " = default" : "";
    }

    private static string Joined(
        MethodSignature<string> signature,
        string[] names,
        string[] prefixes,
        string[] defaults,
        bool extension
    )
    {
        return string.Join(
            ", ",
            signature.ParameterTypes.Select(
                (type, index) =>
                    (index is 0 && extension ? "this " : "")
                    + prefixes[index]
                    + (prefixes[index] is "out " or "in " ? Clean(type)[4..] : Clean(type))
                    + " "
                    + (names[index] is { Length: > 0 } name ? name : "arg" + index)
                    + defaults[index]
            )
        );
    }

    private string Constraints(GenericParameterHandleCollection handles, Generics context)
    {
        var text = new StringBuilder();
        foreach (var handle in handles)
        {
            var parameter = _reader.GetGenericParameter(handle);
            List<string> parts = [];
            var attributes = parameter.Attributes;
            if ((attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0)
            {
                parts.Add("struct");
            }
            else if ((attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0)
            {
                parts.Add("class");
            }

            parts.AddRange(
                parameter
                    .GetConstraints()
                    .Select(c => Decode(_reader.GetGenericParameterConstraint(c).Type, context))
                    .Where(name => name is not "ValueType")
            );
            if (
                (attributes & GenericParameterAttributes.DefaultConstructorConstraint) != 0
                && (attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) == 0
            )
            {
                parts.Add("new()");
            }

            if (parts.Count > 0)
            {
                text.Append(" where ")
                    .Append(_reader.GetString(parameter.Name))
                    .Append(" : ")
                    .Append(string.Join(", ", parts));
            }
        }

        return text.ToString();
    }

    private string Decode(EntityHandle handle, Generics context) =>
        handle.Kind switch
        {
            HandleKind.TypeDefinition => Formatter.Instance.GetTypeFromDefinition(
                _reader,
                (TypeDefinitionHandle)handle,
                0
            ),
            HandleKind.TypeReference => Formatter.Instance.GetTypeFromReference(
                _reader,
                (TypeReferenceHandle)handle,
                0
            ),
            HandleKind.TypeSpecification => _reader
                .GetTypeSpecification((TypeSpecificationHandle)handle)
                .DecodeSignature(Formatter.Instance, context),
            _ => "?",
        };

    private void Attributes(StringBuilder text, CustomAttributeHandleCollection attributes, string indent)
    {
        if (HasAttribute(attributes, "ObsoleteAttribute"))
        {
            text.Append(indent).Append("[Obsolete]\n");
        }
    }

    private bool HasAttribute(CustomAttributeHandleCollection attributes, string name) =>
        attributes.Any(handle => AttributeName(_reader.GetCustomAttribute(handle)) == name);

    private string AttributeName(CustomAttribute attribute)
    {
        switch (attribute.Constructor.Kind)
        {
            case HandleKind.MemberReference:
                var reference = _reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                return reference.Parent.Kind switch
                {
                    HandleKind.TypeReference => _reader.GetString(
                        _reader.GetTypeReference((TypeReferenceHandle)reference.Parent).Name
                    ),
                    HandleKind.TypeDefinition => _reader.GetString(
                        _reader.GetTypeDefinition((TypeDefinitionHandle)reference.Parent).Name
                    ),
                    _ => "",
                };
            case HandleKind.MethodDefinition:
                var method = _reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor);
                return _reader.GetString(_reader.GetTypeDefinition(method.GetDeclaringType()).Name);
            default:
                return "";
        }
    }

    private string Constant(ConstantHandle handle)
    {
        var constant = _reader.GetConstant(handle);
        var blob = _reader.GetBlobReader(constant.Value);
        return constant.TypeCode switch
        {
            ConstantTypeCode.Boolean => blob.ReadBoolean() ? "true" : "false",
            ConstantTypeCode.Char => "'" + blob.ReadChar() + "'",
            ConstantTypeCode.SByte => Invariant(blob.ReadSByte()),
            ConstantTypeCode.Byte => Invariant(blob.ReadByte()),
            ConstantTypeCode.Int16 => Invariant(blob.ReadInt16()),
            ConstantTypeCode.UInt16 => Invariant(blob.ReadUInt16()),
            ConstantTypeCode.Int32 => Invariant(blob.ReadInt32()),
            ConstantTypeCode.UInt32 => Invariant(blob.ReadUInt32()),
            ConstantTypeCode.Int64 => Invariant(blob.ReadInt64()),
            ConstantTypeCode.UInt64 => Invariant(blob.ReadUInt64()),
            ConstantTypeCode.Single => Invariant(blob.ReadSingle()),
            ConstantTypeCode.Double => Invariant(blob.ReadDouble()),
            // a string constant is raw UTF-16; a null one is a NullReference constant
            ConstantTypeCode.String => Quoted(blob.ReadUTF16(blob.Length)),
            // a struct's or a reference's default, as 'CancellationToken token = default' writes it
            _ => "default",
        };
    }

    private static string Quoted(string text) =>
        "\""
        + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        + "\"";

    private static string Invariant(IFormattable value) =>
        value.ToString(null, System.Globalization.CultureInfo.InvariantCulture);

    private static bool Exposed(FieldAttributes access) =>
        access is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem;

    private static string Access(TypeAttributes attributes) =>
        (attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.NestedFamily => "protected",
            TypeAttributes.NestedFamORAssem => "protected internal",
            _ => "public",
        };

    private static string FieldAccess(FieldAttributes attributes) =>
        (attributes & FieldAttributes.FieldAccessMask) switch
        {
            FieldAttributes.Family => "protected",
            FieldAttributes.FamORAssem => "protected internal",
            _ => "public",
        };

    private static string MethodAccess(MethodAttributes attributes) =>
        (attributes & MethodAttributes.MemberAccessMask) switch
        {
            MethodAttributes.Family => "protected",
            MethodAttributes.FamORAssem => "protected internal",
            _ => "public",
        };

    private static string Modifiers(MethodDefinition method)
    {
        var attributes = method.Attributes;
        if ((attributes & MethodAttributes.Static) != 0)
        {
            return "static ";
        }

        if ((attributes & MethodAttributes.Abstract) != 0)
        {
            return "abstract ";
        }

        if ((attributes & MethodAttributes.Virtual) == 0)
        {
            return "";
        }

        var newSlot = (attributes & MethodAttributes.NewSlot) != 0;
        var final = (attributes & MethodAttributes.Final) != 0;
        return (newSlot, final) switch
        {
            (false, true) => "sealed override ",
            (false, false) => "override ",
            (true, false) => "virtual ",
            _ => "",
        };
    }

    private static readonly Dictionary<string, string> OperatorSymbols = new(StringComparer.Ordinal)
    {
        ["op_Equality"] = "==",
        ["op_Inequality"] = "!=",
        ["op_Addition"] = "+",
        ["op_Subtraction"] = "-",
        ["op_Multiply"] = "*",
        ["op_Division"] = "/",
        ["op_Modulus"] = "%",
        ["op_LessThan"] = "<",
        ["op_GreaterThan"] = ">",
        ["op_LessThanOrEqual"] = "<=",
        ["op_GreaterThanOrEqual"] = ">=",
        ["op_UnaryNegation"] = "-",
        ["op_UnaryPlus"] = "+",
        ["op_LogicalNot"] = "!",
        ["op_BitwiseAnd"] = "&",
        ["op_BitwiseOr"] = "|",
        ["op_ExclusiveOr"] = "^",
        ["op_Increment"] = "++",
        ["op_Decrement"] = "--",
        ["op_True"] = "true",
        ["op_False"] = "false",
    };

    private static string Operator(string name, string returnType) =>
        name switch
        {
            "op_Implicit" => "static implicit operator " + returnType,
            "op_Explicit" => "static explicit operator " + returnType,
            _ => returnType + " operator " + OperatorSymbols.GetValueOrDefault(name, name[3..]),
        };

    /// <summary>A type as written in a declaration: without the markers the formatter keeps for init setters.</summary>
    private static string Clean(string type) => type.Replace(Formatter.InitMarker, "", StringComparison.Ordinal);

    /// <summary>A metadata name without its generic arity (List`1 → List).</summary>
    private static string Plain(string name) =>
        name.IndexOf('`', StringComparison.Ordinal) is var tick and > 0 ? name[..tick] : name;

    private static void Summary(StringBuilder text, string summary, string indent)
    {
        if (summary.Length > 0)
        {
            text.Append(indent).Append("/// ").Append(summary).Append('\n');
        }
    }

    /// <summary>The summaries of an XML documentation file by member id, each on one line.</summary>
    private static Dictionary<string, string> Documentation(string? xml)
    {
        Dictionary<string, string> docs = new(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return docs;
        }

        try
        {
            foreach (var member in XDocument.Parse(xml).Descendants("member"))
            {
                var name = (string?)member.Attribute("name");
                var summary = member.Element("summary");
                if (name is null || summary is null)
                {
                    continue;
                }

                var text = string.Concat(
                        summary
                            .Nodes()
                            .Select(node =>
                                node switch
                                {
                                    XText plain => plain.Value,
                                    XElement element when element.Attribute("cref") is { } cref => Short(cref.Value),
                                    XElement element when element.Attribute("langword") is { } word => word.Value,
                                    XElement element when element.Attribute("name") is { } parameter => parameter.Value,
                                    XElement element => element.Value,
                                    _ => "",
                                }
                            )
                    )
                    .Split(Blanks, StringSplitOptions.RemoveEmptyEntries);
                docs[name] = string.Join(' ', text);
            }
        }
        catch (XmlException)
        {
            // documentation that cannot be read adds nothing
        }

        return docs;
    }

    /// <summary>A cref's last name (T:System.String → String).</summary>
    private static string Short(string cref)
    {
        var name = cref.Length > 2 && cref[1] is ':' ? cref[2..] : cref;
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        name = paren > 0 ? name[..paren] : name;
        return Plain(name[(name.LastIndexOf('.', StringComparison.Ordinal) + 1)..]);
    }

    /// <summary>The generic parameters names in scope: the type's (outer types' included) and the method's.</summary>
    private sealed record Generics(string[] Type, string[] Method);

    /// <summary>Writes signature types as C# does, with keywords and short names (Task&lt;int&gt;, string[], int?).</summary>
    private sealed class Formatter : ISignatureTypeProvider<string, Generics>
    {
        /// <summary>Kept on a setter's return type when it is init-only (modreq IsExternalInit).</summary>
        public const string InitMarker = "\u0001init";

        public static readonly Formatter Instance = new();

        public string GetPrimitiveType(PrimitiveTypeCode typeCode) =>
            typeCode switch
            {
                PrimitiveTypeCode.Void => "void",
                PrimitiveTypeCode.Boolean => "bool",
                PrimitiveTypeCode.Char => "char",
                PrimitiveTypeCode.SByte => "sbyte",
                PrimitiveTypeCode.Byte => "byte",
                PrimitiveTypeCode.Int16 => "short",
                PrimitiveTypeCode.UInt16 => "ushort",
                PrimitiveTypeCode.Int32 => "int",
                PrimitiveTypeCode.UInt32 => "uint",
                PrimitiveTypeCode.Int64 => "long",
                PrimitiveTypeCode.UInt64 => "ulong",
                PrimitiveTypeCode.Single => "float",
                PrimitiveTypeCode.Double => "double",
                PrimitiveTypeCode.String => "string",
                PrimitiveTypeCode.Object => "object",
                PrimitiveTypeCode.IntPtr => "nint",
                PrimitiveTypeCode.UIntPtr => "nuint",
                PrimitiveTypeCode.TypedReference => "TypedReference",
                _ => typeCode.ToString(),
            };

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeDefinition(handle);
            var name = Plain(reader.GetString(type.Name));
            return type.IsNested
                ? GetTypeFromDefinition(reader, type.GetDeclaringType(), 0) + "." + name
                : Keyword(reader.GetString(type.Namespace), name);
        }

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var type = reader.GetTypeReference(handle);
            var name = Plain(reader.GetString(type.Name));
            if (type.ResolutionScope.Kind is HandleKind.TypeReference)
            {
                return GetTypeFromReference(reader, (TypeReferenceHandle)type.ResolutionScope, 0) + "." + name;
            }

            return Keyword(type.Namespace.IsNil ? "" : reader.GetString(type.Namespace), name);
        }

        public string GetTypeFromSpecification(
            MetadataReader reader,
            Generics genericContext,
            TypeSpecificationHandle handle,
            byte rawTypeKind
        ) => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetArrayType(string elementType, ArrayShape shape) =>
            elementType + "[" + new string(',', Math.Max(0, shape.Rank - 1)) + "]";

        public string GetByReferenceType(string elementType) => "ref " + elementType;

        public string GetPointerType(string elementType) => elementType + "*";

        public string GetPinnedType(string elementType) => elementType;

        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            if (genericType is "Nullable" && typeArguments.Length is 1)
            {
                return typeArguments[0] + "?";
            }

            if (genericType.StartsWith("ValueTuple", StringComparison.Ordinal) && typeArguments.Length is > 1 and < 8)
            {
                return "(" + string.Join(", ", typeArguments) + ")";
            }

            return genericType + "<" + string.Join(", ", typeArguments) + ">";
        }

        public string GetGenericTypeParameter(Generics genericContext, int index) =>
            index < genericContext.Type.Length ? genericContext.Type[index] : "T" + index;

        public string GetGenericMethodParameter(Generics genericContext, int index) =>
            index < genericContext.Method.Length ? genericContext.Method[index] : "M" + index;

        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) =>
            isRequired && modifier is "IsExternalInit" ? unmodifiedType + InitMarker : unmodifiedType;

        public string GetFunctionPointerType(MethodSignature<string> signature) =>
            "delegate*<" + string.Join(", ", signature.ParameterTypes.Append(signature.ReturnType)) + ">";

        /// <summary>A type's C# keyword when it has one (System.Int32 → int), else its name.</summary>
        private static string Keyword(string space, string name) =>
            space is "System"
                ? name switch
                {
                    "Void" => "void",
                    "Boolean" => "bool",
                    "Char" => "char",
                    "SByte" => "sbyte",
                    "Byte" => "byte",
                    "Int16" => "short",
                    "UInt16" => "ushort",
                    "Int32" => "int",
                    "UInt32" => "uint",
                    "Int64" => "long",
                    "UInt64" => "ulong",
                    "Single" => "float",
                    "Double" => "double",
                    "Decimal" => "decimal",
                    "String" => "string",
                    "Object" => "object",
                    _ => name,
                }
                : name;
    }
}

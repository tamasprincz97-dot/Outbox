using CommunityToolkit.Diagnostics;
using System.Reflection;

namespace Princz.Outbox;

/// <summary>
/// The names MassTransit 8.5 and Wolverine 6.59 give a message type, for plain types only: not nested, not generic, with a
/// namespace, and without a naming attribute on the type or a base class. Any other type throws and names the override to
/// set. The parity tests compare each rule with the framework's own implementation.
/// </summary>
internal static class OutboxWireNames
{
    private const string UrnPrefix = "urn:message:";

    // Detected by full name, so the core references neither framework. The value is never read.
    private static readonly string[] s_massTransitNameAttributes = ["MassTransit.MessageUrnAttribute", "MassTransit.EntityNameAttribute"];
    private static readonly string[] s_wolverineNameAttributes = ["Wolverine.Attributes.MessageIdentityAttribute"];

    // MassTransit's own interfaces that its publisher leaves out of the URN list (MessageTypeCache.CheckIfValidMessageType).
    private static readonly HashSet<string> s_massTransitInvalidGenerics = new(StringComparer.Ordinal)
    {
        "MassTransit.CorrelatedBy`1", "MassTransit.Orchestrates`1", "MassTransit.InitiatedBy`1",
        "MassTransit.InitiatedByOrOrchestrates`1", "MassTransit.Observes`2",
    };
    private static readonly string[] s_massTransitContexts = ["MassTransit.SendContext", "MassTransit.ConsumeContext", "MassTransit.ReceiveContext"];

    /// <summary>MassTransit's URN of <paramref name="type"/>: <c>urn:message:Ns:Name</c>.</summary>
    internal static string MassTransitUrn(Type type)
    {
        RequirePlain(type, s_massTransitNameAttributes, "the URN list (Urns)");
        return $"{UrnPrefix}{type.Namespace}:{type.Name}";
    }

    /// <summary>MassTransit's RabbitMQ entity (type exchange) name of <paramref name="type"/>: <c>Ns:Name</c>.</summary>
    internal static string MassTransitEntityName(Type type)
    {
        RequirePlain(type, s_massTransitNameAttributes, "the entity name (EntityName)");
        return $"{type.Namespace}:{type.Name}";
    }

    /// <summary>MassTransit's RabbitMQ entity name of any message type, nested and generic ones too.</summary>
    internal static string MassTransitTopologyEntityName(Type type)
    {
        if (NamingAttribute(type, s_massTransitNameAttributes) is { } attribute)
            ThrowHelper.ThrowArgumentException($"{type} carries {attribute}, so its exchange name is not computed here.");
        return RabbitMqName(type);
    }

    // MassTransit's RabbitMqMessageNameFormatter: Ns:Outer-Name, and Name--Arg1::Other.Ns:Arg2-- for a generic type, where an
    // argument leaves out the namespace it shares with the type directly around it. A type nested in a generic type has
    // inherited arguments and a name MassTransit forms differently, so it is refused.
    private static string RabbitMqName(Type type, string? scope = null)
    {
        if (type.DeclaringType is { IsGenericType: true })
            ThrowHelper.ThrowArgumentException($"{type} is nested in a generic type, so its exchange name is not computed here.");
        var name = type.Name;
        if (type.IsGenericType)
            name = name[..name.IndexOf('`')] + "--"
                + string.Join("::", type.GetGenericArguments().Select(a => RabbitMqName(a, type.Namespace))) + "--";
        for (var outer = type.DeclaringType; outer is not null; outer = outer.DeclaringType) name = outer.Name + "-" + name;
        return (scope is not null && type.Namespace == scope ? "" : type.Namespace + ":") + name;
    }

    /// <summary>Wolverine's message type name of <paramref name="type"/>: its full name.</summary>
    internal static string WolverineTypeName(Type type)
    {
        RequirePlain(type, s_wolverineNameAttributes, "the Wolverine type name (TypeName)");
        return type.FullName!;
    }

    /// <summary>
    /// What MassTransit's publisher lists in <c>messageType</c>: the URN of <paramref name="type"/>, then of each base class
    /// up to the first that is not a valid message type, then of each valid interface.
    /// </summary>
    internal static string[] MassTransitUrns(Type type)
    {
        List<string> urns = [MassTransitUrn(type)];
        foreach (var implemented in MassTransitImplementedTypes(type)) urns.Add(MassTransitUrn(implemented));
        return [.. urns];
    }

    /// <summary>
    /// The base classes of <paramref name="type"/> up to the first that is not a valid message type, then its valid
    /// interfaces: the rest of the URN list, and the types whose exchanges MassTransit's RabbitMQ publisher binds the type's
    /// own exchange to (run).
    /// </summary>
    internal static IEnumerable<Type> MassTransitImplementedTypes(Type type)
    {
        for (var baseType = type.BaseType; baseType is not null && IsValidMassTransitMessageType(baseType); baseType = baseType.BaseType)
            yield return baseType;
        foreach (var contract in type.GetInterfaces())
            if (IsValidMassTransitMessageType(contract))
                yield return contract;
    }

    // MessageTypeCache.CheckIfValidMessageType: a namespace, outside System and the core library, not a context, and not one
    // of MassTransit's saga or correlation interfaces. A valid generic type then fails RequirePlain and asks for the list.
    internal static bool IsValidMassTransitMessageType(Type type)
    {
        var ns = type.Namespace;
        if (ns is null || ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal)) return false;
        if (type.Assembly == typeof(object).Assembly) return false;
        if (type.IsGenericType && s_massTransitInvalidGenerics.Contains(type.GetGenericTypeDefinition().FullName!)) return false;
        foreach (var contract in type.GetInterfaces())
            if (Array.IndexOf(s_massTransitContexts, contract.FullName) >= 0) return false;
        return true;
    }

    private static void RequirePlain(Type type, string[] nameAttributes, string overrideName)
    {
        string? reason = null;
        if (type.Namespace is null) reason = "has no namespace";
        else if (type.IsNested) reason = "is nested";
        else if (type.IsGenericType) reason = "is generic";
        else if (NamingAttribute(type, nameAttributes) is { } attribute) reason = $"carries {attribute}";
        if (reason is not null)
            ThrowHelper.ThrowArgumentException($"{type} {reason}, so its name is not computed here. Set {overrideName} on its wire format.");
    }

    // On the type or a base class: MassTransit's and Wolverine's attributes are inherited.
    private static string? NamingAttribute(Type type, string[] nameAttributes)
    {
        for (var current = type; current is not null; current = current.BaseType)
            foreach (var data in CustomAttributeData.GetCustomAttributes(current))
                if (Array.IndexOf(nameAttributes, data.AttributeType.FullName) >= 0)
                    return $"[{data.AttributeType.Name}]" + (current == type ? "" : $" on its base class {current}");
        return null;
    }
}

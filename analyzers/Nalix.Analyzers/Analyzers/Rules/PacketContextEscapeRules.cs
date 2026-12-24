// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX076: a pooled packet context or packet that escapes the handler.</summary>
/// <remarks>
/// Nalix core assemblies are matched by type. Every other assembly is matched by provenance: only the context a
/// packet handler or middleware was given, its <c>Packet</c>, and locals initialized once from either of them.
/// </remarks>
internal static class PacketContextEscapeRules
{
    // Bounds the walk through locals initialized from other locals, which is cyclic in code that does not compile.
    private const int MaxLocalDepth = 8;
    internal static void AnalyzeContextEscape(OperationAnalysisContext context, SymbolSet symbols)
    {
        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!CoreAssemblies.IsNalixCoreAssembly(assemblyName))
        {
            AnalyzeHandlerEscape(context, symbols);
            return;
        }

        switch (context.Operation)
        {
            case ISimpleAssignmentOperation assignment:
                AnalyzeFieldPropertyAssignment(context, assignment, symbols);
                break;

            case IInvocationOperation invocation:
                AnalyzeContextEscapeInvocation(context, invocation, symbols);
                break;

            case IEventAssignmentOperation eventAssignment:
                AnalyzeEventAssignment(context, eventAssignment, symbols);
                break;

            default:
                break;
        }
    }

    private static void AnalyzeFieldPropertyAssignment(
        OperationAnalysisContext context,
        ISimpleAssignmentOperation assignment,
        SymbolSet symbols)
    {
        if (assignment.Target is not IFieldReferenceOperation and not IPropertyReferenceOperation)
        {
            return;
        }

        // Skip null assignments (e.g., _context = null in ResetForPool)
        if (assignment.Value.ConstantValue is { HasValue: true, Value: null })
        {
            return;
        }

        ITypeSymbol? valueType = assignment.Value.Type;
        if (valueType is null)
        {
            return;
        }

        if (IsPacketContextType(valueType, symbols))
        {
            string targetDesc = assignment.Target switch
            {
                IFieldReferenceOperation f => $"field '{f.Field.Name}'",
                IPropertyReferenceOperation p => $"property '{p.Property.Name}'",
                _ => "member"
            };
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.PacketContextEscapesHandlerScope,
                assignment.Syntax.GetLocation(),
                "PacketContext",
                $"Assigning to {targetDesc} extends the pooled context lifetime beyond the handler."));
        }
        else if (IsPacketType(valueType, symbols))
        {
            string targetDesc = assignment.Target switch
            {
                IFieldReferenceOperation f => $"field '{f.Field.Name}'",
                IPropertyReferenceOperation p => $"property '{p.Property.Name}'",
                _ => "member"
            };
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.PacketContextEscapesHandlerScope,
                assignment.Syntax.GetLocation(),
                "Packet",
                $"Assigning Packet to {targetDesc} extends the pooled packet lifetime beyond the handler."));
        }
    }

    private static void AnalyzeContextEscapeInvocation(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        SymbolSet symbols)
    {
        IMethodSymbol targetMethod = invocation.TargetMethod;

        // Pattern: Task.Run(() => context/packet)
        if (IsOffloadMethod(targetMethod) && invocation.Arguments.Length >= 1)
        {
            IArgumentOperation firstArg = invocation.Arguments[0];
            if (ArgumentCapturesContextOrPacket(firstArg, symbols))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.PacketContextEscapesHandlerScope,
                    invocation.Syntax.GetLocation(),
                    "PacketContext",
                    $"Offloading to '{targetMethod.ContainingType.Name}.{targetMethod.Name}' with a delegate that captures a pooled context or packet."));
            }
        }

        // Pattern: collection.Add(context) / queue.Enqueue(context.Packet)
        if (IsCollectionAddMethod(targetMethod) && invocation.Arguments.Length >= 1)
        {
            // IArgumentOperation.Type is always null; the type is on the value, under any conversion to the parameter type.
            ITypeSymbol? argumentType = OperationValues.UnwrapConversions(invocation.Arguments[0].Value).Type;
            bool isContext = IsPacketContextType(argumentType, symbols);
            if (isContext || IsPacketType(argumentType, symbols))
            {
                string typeName = isContext ? "PacketContext" : "Packet";
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.PacketContextEscapesHandlerScope,
                    invocation.Syntax.GetLocation(),
                    typeName,
                    $"Adding to a collection via '{targetMethod.Name}' extends the pooled lifetime beyond the handler."));
            }
        }
    }

    private static void AnalyzeEventAssignment(
        OperationAnalysisContext context,
        IEventAssignmentOperation eventAssignment,
        SymbolSet symbols)
    {
        // IEventAssignmentOperation doesn't expose a Value property directly;
        // walk child operations to find the delegate/value being assigned.
        foreach (IOperation child in eventAssignment.ChildOperations)
        {
            if (child is IDelegateCreationOperation delegateCreation
                && delegateCreation.Target is IAnonymousFunctionOperation lambda)
            {
                if (LambdaCapturesContextOrPacket(lambda, symbols))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PacketContextEscapesHandlerScope,
                        eventAssignment.Syntax.GetLocation(),
                        "PacketContext",
                        "Event subscription with a delegate that captures a pooled context or packet."));
                }

                return;
            }
        }
    }

    private static void AnalyzeHandlerEscape(OperationAnalysisContext context, SymbolSet symbols)
    {
        // Runs on every keystroke: each case rejects on operation kind or method name before it looks at symbols.
        switch (context.Operation)
        {
            case ISimpleAssignmentOperation assignment:
                AnalyzeHandlerStore(context, assignment, symbols);
                break;

            case ICoalesceAssignmentOperation assignment:
                AnalyzeHandlerStore(context, assignment, symbols);
                break;

            case IInvocationOperation invocation:
                switch (invocation.TargetMethod.Name)
                {
                    case "Add":
                    case "TryAdd":
                    case "Enqueue":
                    case "TryEnqueue":
                    case "Push":
                    case "Insert":
                    case "TryWrite":
                    case "WriteAsync":
                        AnalyzeHandlerCollectionAdd(context, invocation, symbols);
                        break;

                    case "Run":
                    case "StartNew":
                    case "QueueUserWorkItem":
                    case "UnsafeQueueUserWorkItem":
                        AnalyzeHandlerOffload(context, invocation, symbols);
                        break;

                    default:
                        break;
                }

                break;

            case IEventAssignmentOperation { Adds: true } eventAssignment:
                AnalyzeHandlerEventSubscription(context, eventAssignment, symbols);
                break;

            default:
                break;
        }
    }

    // A field, property or element that outlives the call.
    private static void AnalyzeHandlerStore(OperationAnalysisContext context, IAssignmentOperation assignment, SymbolSet symbols)
    {
        IOperation value = UnwrapSameValue(assignment.Value);
        if (!CanBeTracked(value)
            || !IsLongLived(assignment.Target, requireMember: true)
            || !TryGetHandlerContext(context.ContainingSymbol, symbols, out IParameterSymbol? handlerContext)
            || !TryGetTracked(value, handlerContext!, 0, out string? kind))
        {
            return;
        }

        Report(context, assignment, kind!, "Storing it in a member that outlives the call extends the pooled lifetime beyond the handler.");
    }

    private static void AnalyzeHandlerCollectionAdd(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        IOperation? receiver = invocation.Instance;
        int firstArgument = 0;
        if (receiver is null && invocation.TargetMethod.IsExtensionMethod && invocation.Arguments.Length > 0)
        {
            receiver = invocation.Arguments[0].Value;
            firstArgument = 1;
        }

        // A bare 'this' or 'base' receiver is a call to the type's own method, not an add to a collection it holds.
        if (receiver is null
            || OperationValues.UnwrapConversions(receiver) is IInstanceReferenceOperation
            || !IsLongLived(receiver, requireMember: false)
            || !TryGetHandlerContext(context.ContainingSymbol, symbols, out IParameterSymbol? handlerContext))
        {
            return;
        }

        for (int i = firstArgument; i < invocation.Arguments.Length; i++)
        {
            if (TryGetTracked(invocation.Arguments[i].Value, handlerContext!, 0, out string? kind))
            {
                Report(context, invocation, kind!, $"Adding to a collection via '{invocation.TargetMethod.Name}' extends the pooled lifetime beyond the handler.");
                return;
            }
        }
    }

    // Awaited, returned or locally held work may finish before the handler does, so only work it lets go of counts.
    private static void AnalyzeHandlerOffload(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        IMethodSymbol method = invocation.TargetMethod;
        if (!IsOffloadType(method.ContainingType?.OriginalDefinition, symbols)
            || !IsResultAbandoned(invocation)
            || !TryGetHandlerContext(context.ContainingSymbol, symbols, out IParameterSymbol? handlerContext))
        {
            return;
        }

        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            if (TryGetTracked(argument.Value, handlerContext!, 0, out string? kind)
                || TryGetCaptured(argument.Value, handlerContext!, out kind))
            {
                Report(context, invocation, kind!, $"Offloading it to '{method.ContainingType!.Name}.{method.Name}' lets it run after the handler returns.");
                return;
            }
        }
    }

    private static void AnalyzeHandlerEventSubscription(
        OperationAnalysisContext context,
        IEventAssignmentOperation eventAssignment,
        SymbolSet symbols)
    {
        if (!TryGetHandlerContext(context.ContainingSymbol, symbols, out IParameterSymbol? handlerContext)
            || !TryGetCaptured(eventAssignment.HandlerValue, handlerContext!, out string? kind))
        {
            return;
        }

        Report(context, eventAssignment, kind!, "Event subscription with a delegate that captures it.");
    }

    private static void Report(OperationAnalysisContext context, IOperation operation, string kind, string reason)
        => context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.PacketContextEscapesHandlerScope,
            operation.Syntax.GetLocation(),
            kind,
            reason));

    // The context parameter of a [PacketOpcode] method on a [PacketHandler] type, or of IPacketMiddleware<T>.InvokeAsync.
    private static bool TryGetHandlerContext(ISymbol containingSymbol, SymbolSet symbols, out IParameterSymbol? handlerContext)
    {
        handlerContext = null;
        if (containingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        foreach (IParameterSymbol parameter in method.Parameters)
        {
            ISymbol definition = parameter.Type.OriginalDefinition;
            if (SymbolEqualityComparer.Default.Equals(definition, symbols.PacketContextInterface)
                || SymbolEqualityComparer.Default.Equals(definition, symbols.PacketContextType))
            {
                handlerContext = parameter;
                break;
            }
        }

        return handlerContext is not null && (IsOpcodeHandler(method, symbols) || IsMiddlewareInvoke(method, symbols));
    }

    private static bool IsOpcodeHandler(IMethodSymbol method, SymbolSet symbols)
        => SymbolMatching.HasAttributeExact(method, symbols.PacketOpcodeAttribute)
           && SymbolMatching.HasAttributeExact(method.ContainingType, symbols.ControllerAttribute);

    internal static bool IsMiddlewareInvoke(IMethodSymbol method, SymbolSet symbols)
    {
        if (symbols.PacketMiddlewareType is null || (method.Name != "InvokeAsync" && method.ExplicitInterfaceImplementations.IsEmpty))
        {
            return false;
        }

        INamedTypeSymbol type = method.ContainingType;
        foreach (INamedTypeSymbol contract in type.AllInterfaces)
        {
            if (!SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, symbols.PacketMiddlewareType))
            {
                continue;
            }

            foreach (ISymbol member in contract.GetMembers("InvokeAsync"))
            {
                // The implementation found may be the base method that 'method' overrides.
                ISymbol? implementation = type.FindImplementationForInterfaceMember(member);
                for (IMethodSymbol? current = method; current is not null; current = current.OverriddenMethod)
                {
                    if (SymbolEqualityComparer.Default.Equals(implementation, current))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool CanBeTracked(IOperation value)
        => value is IParameterReferenceOperation or ILocalReferenceOperation or IPropertyReferenceOperation { Property.Name: "Packet" };

    // A user-defined conversion returns a new value, so what it converts is not followed through it.
    private static IOperation UnwrapSameValue(IOperation operation)
    {
        while (operation is IConversionOperation { OperatorMethod: null } conversion)
        {
            operation = conversion.Operand;
        }

        return operation;
    }

    private static bool TryGetTracked(IOperation value, IParameterSymbol handlerContext, int depth, out string? kind)
    {
        kind = null;
        switch (UnwrapSameValue(value))
        {
            case IParameterReferenceOperation parameter when SymbolEqualityComparer.Default.Equals(parameter.Parameter, handlerContext):
                kind = "PacketContext";
                return true;

            case IPropertyReferenceOperation { Property.Name: "Packet", Instance: { } instance }
                when TryGetTracked(instance, handlerContext, depth, out string? owner) && owner == "PacketContext":
                kind = "Packet";
                return true;

            case ILocalReferenceOperation local when depth < MaxLocalDepth:
                return TryGetTrackedLocal(local, handlerContext, depth + 1, out kind);

            default:
                return false;
        }
    }

    // A local counts only when its initializer is the single thing ever written to it.
    private static bool TryGetTrackedLocal(ILocalReferenceOperation reference, IParameterSymbol handlerContext, int depth, out string? kind)
    {
        kind = null;
        ILocalSymbol local = reference.Local;
        // An implicit conversion has no syntax of its own, so it is the parent of the operation found for the initializer.
        if (local.DeclaringSyntaxReferences.Length != 1
            || local.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax { Initializer.Value: { } initializer }
            || reference.SemanticModel?.GetOperation(initializer) is not { } initialValue
            || initialValue.Parent is IConversionOperation { OperatorMethod: not null }
            || !TryGetTracked(initialValue, handlerContext, depth, out kind))
        {
            return false;
        }

        IOperation root = reference;
        while (root.Parent is not null)
        {
            root = root.Parent;
        }

        foreach (IOperation descendant in root.Descendants())
        {
            if (descendant is ILocalReferenceOperation other
                && SymbolEqualityComparer.Default.Equals(other.Local, local)
                && IsWritten(other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsWritten(IOperation reference)
    {
        // (local, other) = ... writes through the tuple.
        while (reference.Parent is ITupleOperation tuple)
        {
            reference = tuple;
        }

        return reference.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == reference,
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
            _ => false
        };
    }

    // Whether the delegate is a lambda that uses a tracked value of the handler; its own parameters are not tracked.
    private static bool TryGetCaptured(IOperation value, IParameterSymbol handlerContext, out string? kind)
    {
        kind = null;
        if (OperationValues.UnwrapConversions(value) is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda })
        {
            return false;
        }

        foreach (IOperation descendant in lambda.Descendants())
        {
            if (CanBeTracked(descendant)
                && !IsInNameOf(descendant, lambda)
                && TryGetTracked(descendant, handlerContext, 0, out kind))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInNameOf(IOperation operation, IOperation boundary)
    {
        for (IOperation? current = operation.Parent; current is not null && current != boundary; current = current.Parent)
        {
            if (current is INameOfOperation)
            {
                return true;
            }
        }

        return false;
    }

    // Whether the target of a store, or the receiver of a call, is reached from 'this' or from a static member.
    private static bool IsLongLived(IOperation operation, bool requireMember)
    {
        if (requireMember
            && operation is not (IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation)
            && !IsPrimaryConstructorParameter(operation))
        {
            return false;
        }

        IOperation? current = operation;
        while (current is not null)
        {
            switch (OperationValues.UnwrapConversions(current))
            {
                case IFieldReferenceOperation field:
                    if (field.Field.IsStatic)
                    {
                        return true;
                    }

                    current = field.Instance;
                    break;

                case IPropertyReferenceOperation property:
                    if (property.Property.IsStatic)
                    {
                        return true;
                    }

                    current = property.Instance;
                    break;

                case IArrayElementReferenceOperation element:
                    current = element.ArrayReference;
                    break;

                case IConditionalAccessInstanceOperation placeholder:
                    current = GetConditionalReceiver(placeholder);
                    break;

                case IParameterReferenceOperation parameter:
                    return IsPrimaryConstructorParameter(parameter);

                case IInstanceReferenceOperation instance:
                    return instance.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance;

                default:
                    return false;
            }
        }

        return false;
    }

    // Only a primary constructor's parameter can be referenced from a method, which captures it into the instance.
    private static bool IsPrimaryConstructorParameter(IOperation operation)
        => operation is IParameterReferenceOperation { Parameter.ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } };

    // The 'a' that the placeholder of 'a?.b' stands for.
    private static IOperation? GetConditionalReceiver(IOperation placeholder)
    {
        for (IOperation current = placeholder; current.Parent is not null; current = current.Parent)
        {
            if (current.Parent is IConditionalAccessOperation access && access.WhenNotNull == current)
            {
                return access.Operation;
            }
        }

        return null;
    }

    private static bool IsOffloadType(INamedTypeSymbol? type, SymbolSet symbols)
        => type is not null
           && (SymbolEqualityComparer.Default.Equals(type, symbols.TaskType)
               || SymbolEqualityComparer.Default.Equals(type, symbols.TaskFactoryType)
               || SymbolEqualityComparer.Default.Equals(type, symbols.GenericTaskFactoryType)
               || SymbolEqualityComparer.Default.Equals(type, symbols.ThreadPoolType));

    // Discarded as a statement or with '_ =', or stored in a member that outlives the call.
    private static bool IsResultAbandoned(IOperation operation)
    {
        while (operation.Parent is IConversionOperation conversion)
        {
            operation = conversion;
        }

        return operation.Parent switch
        {
            IExpressionStatementOperation => true,
            IAssignmentOperation assignment when assignment.Value == operation
                => assignment.Target is IDiscardOperation || IsLongLived(assignment.Target, requireMember: true),
            _ => false
        };
    }

    private static bool IsOffloadMethod(IMethodSymbol method)
    {
        string name = method.Name;
        string containingType = method.ContainingType?.ToDisplayString() ?? "";

        // Task.Run
        if (name == "Run" && containingType.StartsWith("System.Threading.Tasks.Task", StringComparison.Ordinal))
        {
            return true;
        }

        // Task.Factory.StartNew
        if (name == "StartNew" && containingType.Contains("TaskFactory", StringComparison.Ordinal))
        {
            return true;
        }

        // ThreadPool.QueueUserWorkItem
        if (name == "QueueUserWorkItem" && containingType.Contains("ThreadPool", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool IsCollectionAddMethod(IMethodSymbol method)
    {
        string name = method.Name;
        return name is "Add" or "Enqueue" or "TryWrite" or "Push" or "Insert";
    }

    private static bool ArgumentCapturesContextOrPacket(IArgumentOperation argument, SymbolSet symbols)
    {
        // Check if the argument type itself is context/packet
        if (IsPacketContextType(argument.Type, symbols) || IsPacketType(argument.Type, symbols))
        {
            return true;
        }

        // Check if it's a delegate/lambda that captures context/packet
        if (argument.Value is IDelegateCreationOperation delegateCreation
            && delegateCreation.Target is IAnonymousFunctionOperation lambda)
        {
            return LambdaCapturesContextOrPacket(lambda, symbols);
        }

        // Check if it's a method group
        if (argument.Value is IMethodReferenceOperation methodRef)
        {
            // If the method takes a context/packet parameter, the delegate likely captures it
            foreach (IParameterSymbol param in methodRef.Method.Parameters)
            {
                if (IsPacketContextType(param.Type, symbols) || IsPacketType(param.Type, symbols))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool LambdaCapturesContextOrPacket(IAnonymousFunctionOperation lambda, SymbolSet symbols)
    {
        // Walk the lambda body looking for references to context/packet types
        foreach (IOperation descendant in lambda.Descendants())
        {
            switch (descendant)
            {
                case IParameterReferenceOperation paramRef:
                    if (IsPacketContextType(paramRef.Type, symbols) || IsPacketType(paramRef.Type, symbols))
                    {
                        return true;
                    }
                    break;

                case ILocalReferenceOperation localRef:
                    if (IsPacketContextType(localRef.Type, symbols) || IsPacketType(localRef.Type, symbols))
                    {
                        return true;
                    }
                    break;

                case IFieldReferenceOperation fieldRef:
                    if (IsPacketContextType(fieldRef.Type, symbols) || IsPacketType(fieldRef.Type, symbols))
                    {
                        return true;
                    }
                    break;

                case IPropertyReferenceOperation propRef:
                    if (IsPacketContextType(propRef.Type, symbols) || IsPacketType(propRef.Type, symbols))
                    {
                        return true;
                    }
                    break;

                default:
                    break;
            }
        }

        return false;
    }

    private static bool IsPacketContextType(ITypeSymbol? type, SymbolSet symbols)
    {
        if (type is null)
        {
            return false;
        }

        if (type is INamedTypeSymbol namedType && namedType.IsGenericType)
        {
            INamedTypeSymbol originalDef = namedType.OriginalDefinition;
            if (SymbolMatching.IsSymbol(originalDef, symbols.PacketContextType) || SymbolMatching.IsSymbol(originalDef, symbols.PacketContextInterface))
            {
                return true;
            }
        }

        // Check if the type implements IPacketContext<T>
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (iface.IsGenericType && SymbolMatching.IsSymbol(iface.OriginalDefinition, symbols.PacketContextInterface))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPacketType(ITypeSymbol? type, SymbolSet symbols)
    {
        if (type is null)
        {
            return false;
        }

        // Check if it's the packet interface
        if (SymbolMatching.IsSymbol(type, symbols.PacketInterface))
        {
            return true;
        }

        // Check if it implements IPacket
        foreach (INamedTypeSymbol iface in type.AllInterfaces)
        {
            if (SymbolMatching.IsSymbol(iface, symbols.PacketInterface))
            {
                return true;
            }
        }

        // Check if it inherits from PacketBase<T>
        ITypeSymbol? current = type.BaseType;
        while (current is not null)
        {
            if (current is INamedTypeSymbol namedBase
                && namedBase.IsGenericType
                && SymbolMatching.IsSymbol(namedBase.OriginalDefinition, symbols.PacketBaseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }
}

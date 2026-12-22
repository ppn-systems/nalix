// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

public sealed partial class PacketHandlerGenerator
{
    private const string AsyncEnumerableTypePrefix = "global::System.Collections.Generic.IAsyncEnumerable<";

    private static void EMIT_COMPILER(StringBuilder sb, ControllerModel controller, string compilerName)
    {
        _ = sb.AppendLine($"    internal sealed class {compilerName} : global::Nalix.Runtime.Dispatching.IPacketHandlerCompiler");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        public void InitializeDependencies()");
        _ = sb.AppendLine("        {");
        if (controller.HasInjectedFields)
        {
            _ = sb.AppendLine($"            {controller.FullyQualifiedName}.__InitializeDependencies();");
        }
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine();
        _ = sb.AppendLine("        public void Build<TPacket>(global::Nalix.Runtime.Dispatching.IPacketHandlerBuilder<TPacket> builder, global::System.Func<object> factory) where TPacket : global::Nalix.Abstractions.Networking.Packets.IPacket");
        _ = sb.AppendLine("        {");

        // Every instance handler of one controller must share one controller object, so the factory
        // runs once per registration rather than once per handler method.
        bool sharesFactoryInstance = !controller.HasInjectedFields && controller.Methods.Any(static m => !m.IsStatic);
        if (sharesFactoryInstance)
        {
            _ = sb.AppendLine("        object __controller = factory();");
        }

        foreach (HandlerMethodModel method in controller.Methods)
        {
            _ = sb.AppendLine($"        builder.RegisterHandler(");
            _ = sb.AppendLine($"            opCode: {method.OpcodeVal},");
            _ = sb.AppendLine($"            metadata: {method.MetadataExpr},");
            _ = sb.AppendLine($"            methodName: \"{method.MethodName}\",");

            string instanceArg = method.IsStatic ? "null" : (controller.HasInjectedFields ? $"{controller.FullyQualifiedName}.Instance" : "__controller");
            _ = sb.AppendLine($"            instance: {instanceArg},");
            _ = sb.AppendLine($"            returnType: typeof({method.ReturnTypeStr}),");
            _ = sb.AppendLine($"            expectedPacketType: {method.ExpectedPacketTypeStr},");

            _ = sb.AppendLine($"            invoker: static (instance, context) =>");
            _ = sb.AppendLine($"            {{");

            string instanceCast = method.IsStatic ? "" : $"(({controller.FullyQualifiedName})instance!).";
            string typeCall = method.IsStatic ? $"{controller.FullyQualifiedName}." : instanceCast;
            // A keyword-named handler such as @event must keep its verbatim prefix where it is called.
            string invocationTarget = typeCall + SerializationMember.AccessName(method.MethodName);
            string contextCast;

            bool isBridged = method.IsGenericContext && method.PacketTypeStr != null;

            // ValueTask<IAsyncEnumerable<T>> or Task<IAsyncEnumerable<T>>: the stream comes back from the awaited result.
            int typeArgStart = method.ReturnTypeStr.IndexOf('<');
            bool awaitsStream = method.ReturnKind is HandlerReturnKind.GenericValueTask or HandlerReturnKind.GenericTask
                && typeArgStart > 0
                && string.CompareOrdinal(method.ReturnTypeStr, typeArgStart + 1, AsyncEnumerableTypePrefix, 0, AsyncEnumerableTypePrefix.Length) == 0;

            if (isBridged)
            {
                _ = sb.AppendLine($"                var concretePacket = ({method.PacketTypeStr})(object)context.Packet;");
                _ = sb.AppendLine($"                var concreteContext = global::Nalix.Runtime.Dispatching.PacketContextBridge.Create<{method.PacketTypeStr}, TPacket>(");
                _ = sb.AppendLine($"                    (global::Nalix.Runtime.Dispatching.PacketContext<TPacket>)context, concretePacket);");
                contextCast = "concreteContext";
            }
            else
            {
                contextCast = "(global::Nalix.Abstractions.Networking.Packets.IPacketContext<TPacket>)context";
            }

            List<string> callArgs = [contextCast];
            if (!method.ScopeParameters.IsDefaultOrEmpty)
            {
                // Resolve the [FromScope] services inside a try, like the handler call itself: a missing service
                // must fail the invoker's ValueTask (so the dispatcher sends the FAIL reply and runs the error hook)
                // instead of escaping synchronously, and a bridged context must still go back to its pool.
                for (int i = 0; i < method.ScopeParameters.Length; i++)
                {
                    ScopeParameterModel sp = method.ScopeParameters[i];
                    string argName = $"__scoped_{sp.Name}_{i}";
                    string nullableSuffix = sp.IsNullable ? "?" : string.Empty;
                    _ = sb.AppendLine($"                {sp.TypeFullyQualifiedStr}{nullableSuffix} {argName};");
                    callArgs.Add(argName);
                }

                _ = sb.AppendLine($"                try");
                _ = sb.AppendLine($"                {{");
                for (int i = 0; i < method.ScopeParameters.Length; i++)
                {
                    ScopeParameterModel sp = method.ScopeParameters[i];
                    string resolver = sp.IsNullable ? "GetService" : "GetRequiredService";
                    _ = sb.AppendLine($"                    __scoped_{sp.Name}_{i} = context.Scope.{resolver}<{sp.TypeFullyQualifiedStr}>();");
                }
                _ = sb.AppendLine($"                }}");
                _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                _ = sb.AppendLine($"                {{");
                if (isBridged)
                {
                    _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                }
                _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                _ = sb.AppendLine($"                }}");
            }

            string invocationArgs = string.Join(", ", callArgs);

            switch (method.ReturnKind)
            {
                case HandlerReturnKind.Void:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    return default;");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                finally");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    return default;");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.NonGenericValueTask:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                global::System.Threading.Tasks.ValueTask __vt;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __vt = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__vt.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        __vt.GetAwaiter().GetResult();");
                        _ = sb.AppendLine($"                        return default;");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    finally");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__vt, concreteContext);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(");
                        _ = sb.AppendLine($"                    global::System.Threading.Tasks.ValueTask vt,");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContext<{method.PacketTypeStr}> ctx)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        await vt;");
                        _ = sb.AppendLine($"                        return null;");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    finally");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                global::System.Threading.Tasks.ValueTask __vt;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __vt = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__vt.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        __vt.GetAwaiter().GetResult();");
                        _ = sb.AppendLine($"                        return default;");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__vt);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(global::System.Threading.Tasks.ValueTask vt)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    await vt;");
                        _ = sb.AppendLine($"                    return null;");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.GenericValueTask:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                {method.ReturnTypeStr} __vt;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __vt = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        if (awaitsStream)
                        {
                            // The awaited stream runs lazily, after this call: it keeps the bridge context rented until
                            // it is consumed (see the AsyncEnumerable case), so the context is returned here only on
                            // failure or when no stream came back.
                            _ = sb.AppendLine($"                if (__vt.IsCompletedSuccessfully)");
                            _ = sb.AppendLine($"                {{");
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        var __res = __vt.Result;");
                            _ = sb.AppendLine($"                        if (__res is null)");
                            _ = sb.AppendLine($"                        {{");
                            _ = sb.AppendLine($"                            global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                            return new global::System.Threading.Tasks.ValueTask<object?>((object?)null);");
                            _ = sb.AppendLine($"                        }}");
                            _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(global::Nalix.Runtime.Dispatching.PacketContextBridge.WrapStream(__res, concreteContext));");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                }}");
                        }
                        else
                        {
                            _ = sb.AppendLine($"                if (__vt.IsCompletedSuccessfully)");
                            _ = sb.AppendLine($"                {{");
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(__vt.Result);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    finally");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                }}");
                        }

                        _ = sb.AppendLine($"                return __AwaitAsync(__vt, concreteContext);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(");
                        _ = sb.AppendLine($"                    {method.ReturnTypeStr} vt,");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContext<{method.PacketTypeStr}> ctx)");
                        _ = sb.AppendLine($"                {{");
                        if (awaitsStream)
                        {
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        var __res = await vt;");
                            _ = sb.AppendLine($"                        if (__res is null)");
                            _ = sb.AppendLine($"                        {{");
                            _ = sb.AppendLine($"                            global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                            return null;");
                            _ = sb.AppendLine($"                        }}");
                            _ = sb.AppendLine($"                        return global::Nalix.Runtime.Dispatching.PacketContextBridge.WrapStream(__res, ctx);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                        throw;");
                            _ = sb.AppendLine($"                    }}");
                        }
                        else
                        {
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return await vt;");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    finally");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                    }}");
                        }
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                {method.ReturnTypeStr} __vt;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __vt = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__vt.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(__vt.Result);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__vt);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync({method.ReturnTypeStr} vt)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return await vt;");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.NonGenericTask:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                global::System.Threading.Tasks.Task __task;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __task = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__task.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return default;");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__task, concreteContext);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(");
                        _ = sb.AppendLine($"                    global::System.Threading.Tasks.Task task,");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContext<{method.PacketTypeStr}> ctx)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        await task;");
                        _ = sb.AppendLine($"                        return null;");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    finally");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                global::System.Threading.Tasks.Task __task;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __task = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__task.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return default;");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__task);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(global::System.Threading.Tasks.Task task)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    await task;");
                        _ = sb.AppendLine($"                    return null;");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.GenericTask:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                {method.ReturnTypeStr} __task;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __task = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        if (awaitsStream)
                        {
                            // The awaited stream runs lazily, after this call: it keeps the bridge context rented until
                            // it is consumed (see the AsyncEnumerable case), so the context is returned here only on
                            // failure or when no stream came back.
                            _ = sb.AppendLine($"                if (__task.IsCompletedSuccessfully)");
                            _ = sb.AppendLine($"                {{");
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        var __res = __task.Result;");
                            _ = sb.AppendLine($"                        if (__res is null)");
                            _ = sb.AppendLine($"                        {{");
                            _ = sb.AppendLine($"                            global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                            return new global::System.Threading.Tasks.ValueTask<object?>((object?)null);");
                            _ = sb.AppendLine($"                        }}");
                            _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(global::Nalix.Runtime.Dispatching.PacketContextBridge.WrapStream(__res, concreteContext));");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                }}");
                        }
                        else
                        {
                            _ = sb.AppendLine($"                if (__task.IsCompletedSuccessfully)");
                            _ = sb.AppendLine($"                {{");
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(__task.Result);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    finally");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                }}");
                        }

                        _ = sb.AppendLine($"                return __AwaitAsync(__task, concreteContext);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync(");
                        _ = sb.AppendLine($"                    {method.ReturnTypeStr} task,");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContext<{method.PacketTypeStr}> ctx)");
                        _ = sb.AppendLine($"                {{");
                        if (awaitsStream)
                        {
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        var __res = await task;");
                            _ = sb.AppendLine($"                        if (__res is null)");
                            _ = sb.AppendLine($"                        {{");
                            _ = sb.AppendLine($"                            global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                            return null;");
                            _ = sb.AppendLine($"                        }}");
                            _ = sb.AppendLine($"                        return global::Nalix.Runtime.Dispatching.PacketContextBridge.WrapStream(__res, ctx);");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    catch");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                        throw;");
                            _ = sb.AppendLine($"                    }}");
                        }
                        else
                        {
                            _ = sb.AppendLine($"                    try");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        return await task;");
                            _ = sb.AppendLine($"                    }}");
                            _ = sb.AppendLine($"                    finally");
                            _ = sb.AppendLine($"                    {{");
                            _ = sb.AppendLine($"                        global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(ctx);");
                            _ = sb.AppendLine($"                    }}");
                        }
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                {method.ReturnTypeStr} __task;");
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    __task = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                if (__task.IsCompletedSuccessfully)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    try");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return new global::System.Threading.Tasks.ValueTask<object?>(__task.Result);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                    catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                    {{");
                        _ = sb.AppendLine($"                        return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                    }}");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                return __AwaitAsync(__task);");
                        _ = sb.AppendLine();
                        _ = sb.AppendLine($"                static async global::System.Threading.Tasks.ValueTask<object?> __AwaitAsync({method.ReturnTypeStr} task)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return await task;");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.AsyncEnumerable:
                    if (isBridged)
                    {
                        // #391: keep concreteContext rented for the whole enumeration instead of returning it
                        // the instant this (lazy, not-yet-started) enumerable object is constructed.
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    var __stream = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    var __wrapped = global::Nalix.Runtime.Dispatching.PacketContextBridge.WrapStream(__stream, concreteContext);");
                        _ = sb.AppendLine($"                    return new global::System.Threading.Tasks.ValueTask<object?>(__wrapped);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    var __stream = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    return new global::System.Threading.Tasks.ValueTask<object?>(__stream);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;

                case HandlerReturnKind.SyncValue:
                default:
                    if (isBridged)
                    {
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    var __res = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    return new global::System.Threading.Tasks.ValueTask<object?>(__res);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                finally");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);");
                        _ = sb.AppendLine($"                }}");
                    }
                    else
                    {
                        _ = sb.AppendLine($"                try");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    var __res = {invocationTarget}({invocationArgs});");
                        _ = sb.AppendLine($"                    return new global::System.Threading.Tasks.ValueTask<object?>(__res);");
                        _ = sb.AppendLine($"                }}");
                        _ = sb.AppendLine($"                catch (global::System.Exception ex)");
                        _ = sb.AppendLine($"                {{");
                        _ = sb.AppendLine($"                    return global::System.Threading.Tasks.ValueTask.FromException<object?>(ex);");
                        _ = sb.AppendLine($"                }}");
                    }
                    break;
            }

            _ = sb.AppendLine($"            }});");
        }

        _ = sb.AppendLine("    }");
        _ = sb.AppendLine("}");
        _ = sb.AppendLine();
    }

    private static void EMIT_PARTIAL_CLASS(SourceProductionContext context, ControllerModel controller)
    {
        if (!controller.HasInjectedFields)
        {
            return;
        }

        string safeName = GetSafeName(controller.FullyQualifiedName);

        StringBuilder sb = new();
        _ = sb.AppendLine("// <auto-generated/>");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();
        bool hasNamespace = controller.NamespaceName.Length > 0;
        if (hasNamespace)
        {
            _ = sb.AppendLine($"namespace {controller.NamespaceName}");
            _ = sb.AppendLine("{");
        }

        foreach (string container in controller.ContainingTypes)
        {
            _ = sb.AppendLine($"    partial {container}");
            _ = sb.AppendLine("    {");
        }

        _ = sb.AppendLine($"    partial {controller.Keyword} {controller.Name}");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine("        [global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        _ = sb.AppendLine("        internal static void __InitializeDependencies()");
        _ = sb.AppendLine("        {");

        foreach (string assignment in controller.InjectedMembersAssignments)
        {
            _ = sb.AppendLine(assignment);
        }

        _ = sb.AppendLine("        }");

        if (!controller.IsStatic)
        {
            _ = sb.AppendLine();
            _ = sb.AppendLine($"        private static {controller.FullyQualifiedName}? __s_instance;");
            _ = sb.AppendLine($"        internal static {controller.FullyQualifiedName} Instance => __s_instance ??= new {controller.FullyQualifiedName}();");
        }

        _ = sb.AppendLine("    }");

        for (int n = 0; n < controller.ContainingTypes.Length; n++)
        {
            _ = sb.AppendLine("    }");
        }

        if (hasNamespace)
        {
            _ = sb.AppendLine("}");
        }

        context.AddSource($"{safeName}_Inject.g.cs", sb.ToString());
    }

    private static string EmitMetadataExpression(IMethodSymbol method, ushort opcode)
    {
        ImmutableArray<AttributeData> attrs = method.GetAttributes();

        string tTimeout = "null";
        string tPermission = "null";
        string tEncryption = "null";
        string tRate = "null";

        List<string> customAttributesList = new();

        foreach (AttributeData a in attrs)
        {
            string? name = a.AttributeClass?.ToDisplayString();
            if (name == null)
            {
                continue;
            }

            if (name == KnownNames.PacketOpcodeAttributeMetadataName ||
                name.StartsWith("System.Runtime.CompilerServices") ||
                name.StartsWith("System.Diagnostics"))
            {
                continue;
            }

            if (name == KnownNames.PacketTimeoutAttributeMetadataName && a.ConstructorArguments.Length > 0)
            {
                tTimeout = $"new global::Nalix.Abstractions.Networking.Packets.PacketTimeoutAttribute((int){a.ConstructorArguments[0].Value})";
            }
            else if (name == KnownNames.PacketPermissionAttributeMetadataName)
            {
                // A bare [PacketPermission] binds the parameterless ctor (default USER); it must still be forwarded.
                // The optional second argument selects the evaluation mode (StrictMatch); dropping it would silently widen the check.
                tPermission = a.ConstructorArguments.Length switch
                {
                    0 => "new global::Nalix.Abstractions.Networking.Packets.PacketPermissionAttribute()",
                    1 => $"new global::Nalix.Abstractions.Networking.Packets.PacketPermissionAttribute((global::Nalix.Abstractions.Security.PermissionLevel){a.ConstructorArguments[0].Value})",
                    _ => $"new global::Nalix.Abstractions.Networking.Packets.PacketPermissionAttribute((global::Nalix.Abstractions.Security.PermissionLevel){a.ConstructorArguments[0].Value}, (global::Nalix.Abstractions.Security.PermissionEvaluation){a.ConstructorArguments[1].Value})",
                };
            }
            else if (name == KnownNames.PacketEncryptionAttributeMetadataName)
            {
                // A bare [PacketEncryption] binds the parameterless ctor (encrypted, default cipher); dropping it would disable encryption.
                tEncryption = $"new global::Nalix.Abstractions.Networking.Packets.PacketEncryptionAttribute({RenderConstructorArguments(a)})";
            }
            else if (name == KnownNames.PacketRateLimitAttributeMetadataName && a.ConstructorArguments.Length > 0)
            {
                // Named arguments (PolicyId, HardLockoutSeconds, MaxSoftViolations) carry the shared bucket and lockout policy.
                tRate = $"new global::Nalix.Abstractions.Networking.Packets.PacketRateLimitAttribute({RenderConstructorArguments(a)}){RenderNamedArguments(a)}";
            }
            else
            {
                // Parse and render custom attribute
                string initCode = RenderCustomAttribute(a);
                if (!string.IsNullOrEmpty(initCode))
                {
                    customAttributesList.Add($"{{ typeof(global::{name}), {initCode} }}");
                }
            }
        }

        string customAttributesExpr = "null";
        if (customAttributesList.Count > 0)
        {
            customAttributesExpr = $@"new global::System.Collections.Generic.Dictionary<global::System.Type, global::System.Attribute>()
                {{
                    {string.Join(",\n                    ", customAttributesList)}
                }}";
        }

        return $@"new global::Nalix.Abstractions.Networking.Packets.PacketMetadata(
                opCode: new global::Nalix.Abstractions.Networking.Packets.PacketOpcodeAttribute({opcode}),
                timeout: {tTimeout},
                permission: {tPermission},
                encryption: {tEncryption},
                rateLimit: {tRate},
                customAttributes: {customAttributesExpr})";
    }

    private static string RenderCustomAttribute(AttributeData attr)
    {
        if (attr.AttributeClass == null)
        {
            return "";
        }

        string typeName = attr.AttributeClass.ToDisplayString();

        return $"new global::{typeName}({RenderConstructorArguments(attr)}){RenderNamedArguments(attr)}";
    }

    private static string RenderConstructorArguments(AttributeData attr) =>
        string.Join(", ", attr.ConstructorArguments.Select(RenderTypedConstant));

    private static string RenderNamedArguments(AttributeData attr)
    {
        if (attr.NamedArguments.Length == 0)
        {
            return "";
        }

        IEnumerable<string> namedArgs = attr.NamedArguments.Select(static namedArg => $"{namedArg.Key} = {RenderTypedConstant(namedArg.Value)}");
        return $" {{ {string.Join(", ", namedArgs)} }}";
    }

    private static string RenderTypedConstant(TypedConstant constant)
    {
        if (constant.IsNull)
        {
            return "null";
        }

        if (constant.Kind == TypedConstantKind.Array)
        {
            // The fully qualified form keeps built-in types as keywords: "global::string" would not compile.
            string elementType = ((IArrayTypeSymbol)constant.Type!).ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            IEnumerable<string> elements = constant.Values.Select(RenderTypedConstant);
            return $"new {elementType}[] {{ {string.Join(", ", elements)} }}";
        }

        if (constant.Kind == TypedConstantKind.Enum)
        {
            // "(global::E)-1" parses as a subtraction, so a negative value needs its own parentheses.
            string value = Convert.ToString(constant.Value, CultureInfo.InvariantCulture)!;
            return value.StartsWith("-", StringComparison.Ordinal)
                ? $"(global::{constant.Type!.ToDisplayString()})({value})"
                : $"(global::{constant.Type!.ToDisplayString()}){value}";
        }

        if (constant.Kind == TypedConstantKind.Type)
        {
            return $"typeof({((ITypeSymbol)constant.Value!).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})";
        }

        if (constant.Value is string s)
        {
            return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(s, true);
        }

        if (constant.Value is bool b)
        {
            return b ? "true" : "false";
        }

        // Floating-point text must not depend on the build machine's culture (a comma decimal would not compile).
        if (constant.Value is double d)
        {
            return double.IsNaN(d) ? "double.NaN" : double.IsPositiveInfinity(d) ? "double.PositiveInfinity" : double.IsNegativeInfinity(d) ? "double.NegativeInfinity" : d.ToString("R", CultureInfo.InvariantCulture);
        }

        if (constant.Value is float f)
        {
            return float.IsNaN(f) ? "float.NaN" : float.IsPositiveInfinity(f) ? "float.PositiveInfinity" : float.IsNegativeInfinity(f) ? "float.NegativeInfinity" : f.ToString("R", CultureInfo.InvariantCulture) + "F";
        }

        if (constant.Value is char ch)
        {
            return Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(ch, true);
        }

        return constant.Value is IFormattable formattable
            ? formattable.ToString(null, CultureInfo.InvariantCulture)
            : constant.Value?.ToString() ?? "null";
    }

    private static string GetSafeName(string typeName) => new([.. typeName.Select(c => char.IsLetterOrDigit(c) ? c : '_')]);

    private static string GetDeterministicHash(string text)
    {
        uint hash = 2166136261;
        foreach (char c in text)
        {
            hash = (hash ^ c) * 16777619;
        }
        return hash.ToString("X8");
    }
}

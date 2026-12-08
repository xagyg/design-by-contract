using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

/// <summary>
/// Rewrites one method so that, in order:
///   invariants are checked on entry (outermost public call only),
///   preconditions are checked,
///   parameters used by postconditions and the Old snapshot are captured,
///   the original body runs (every ret now jumps to the epilogue),
///   postconditions and invariants are checked on successful exit
///   (for Task-returning methods, after the task completes).
/// Exceptions thrown by the body skip the exit checks.
/// </summary>
internal sealed class MethodWeaver
{
    private readonly ModuleWeaver weaver;
    private readonly RuntimeRefs rt;
    private readonly TypeDefinition type;
    private readonly MethodDefinition method;
    private readonly List<ContractRef> pre;
    private readonly List<ContractRef> post;
    private readonly MethodDefinition core;
    private readonly MethodBody body;
    private readonly bool isCtor;
    private readonly TypeReference taskResultType;
    private readonly bool isTask;
    private readonly string member;
    private readonly Dictionary<int, VariableDefinition> copies = new Dictionary<int, VariableDefinition>();
    private readonly Dictionary<string, VariableDefinition> olds = new Dictionary<string, VariableDefinition>();
    private VariableDefinition outer;
    private VariableDefinition result;
    private VariableDefinition postOn;

    public MethodWeaver(ModuleWeaver weaver, RuntimeRefs rt, TypeDefinition type, MethodDefinition method,
        List<ContractRef> pre, List<ContractRef> post, MethodDefinition core)
    {
        this.weaver = weaver;
        this.rt = rt;
        this.type = type;
        this.method = method;
        this.pre = pre;
        this.post = post;
        this.core = core;
        body = method.Body;
        isCtor = method.IsConstructor;

        var returnType = method.ReturnType;
        if (returnType.FullName == "System.Threading.Tasks.Task")
        {
            isTask = true;
        }
        else if (returnType is GenericInstanceType git && git.ElementType.FullName == "System.Threading.Tasks.Task`1")
        {
            isTask = true;
            taskResultType = git.GenericArguments[0];
        }

        var parameters = string.Join(", ", method.Parameters.Select(p => p.ParameterType.Name));
        // "FullTypeName|MethodName|Display": the runtime splits it into the exception's properties.
        member = $"{type.FullName}|{method.Name}|{type.Name}.{(isCtor ? "ctor" : method.Name)}({parameters})";
    }

    private bool ReturnsValue => method.ReturnType.MetadataType != MetadataType.Void;

    public void Weave()
    {
        if (post.Any(c => c.Sources.Any(x => x.Kind == SourceKind.Old)) && (method.IsStatic || isCtor))
        {
            weaver.WriteError($"DesignByContract: Old<T> cannot be used in postconditions of static methods or constructors ('{method.FullName}').");
            return;
        }

        if (post.Any(c => c.Sources.Any(x => x.Kind == SourceKind.Result)) && (!ReturnsValue || (isTask && taskResultType == null)))
        {
            weaver.WriteError($"DesignByContract: a postcondition of '{method.FullName}' uses result, but the method returns no value.");
            return;
        }

        if (isTask && (post.Count > 0 || core != null) && method.HasGenericParameters)
        {
            weaver.WriteError($"DesignByContract: postconditions and invariants on generic async methods are not supported yet ('{method.FullName}').");
            return;
        }

        body.SimplifyMacros();
        body.InitLocals = true;
        var handlers = new List<ExceptionHandler>();
        var first = body.Instructions[0];
        var useOuterTry = core != null && !isCtor;
        var prologue = new List<Instruction>();

        // Entry: invariants, preconditions, captured values.
        Instruction tryStart = null;
        if (useOuterTry)
        {
            outer = AddVariable(weaver.Types.BooleanReference);
            prologue.Add(Instruction.Create(OpCodes.Ldarg_0));
            prologue.Add(Instruction.Create(OpCodes.Call, rt.EnterObject));
            prologue.Add(Instruction.Create(OpCodes.Stloc, outer));
            tryStart = Instruction.Create(OpCodes.Nop);
            prologue.Add(tryStart);
            EmitInvariantCheck(prologue, handlers, " on entry", LoadThis, () => Instruction.Create(OpCodes.Ldloc, outer), virtualCall: true);
        }

        if (pre.Count > 0)
        {
            var skipPre = Instruction.Create(OpCodes.Nop);
            EmitLevelGate(prologue, 1, skipPre);
            Guarded(prologue, handlers, list =>
            {
                foreach (var contract in pre)
                {
                    EmitCheck(list, contract, LoadThis, LoadPreSource, rt.PreconditionFailed);
                }
            });
            prologue.Add(skipPre);
        }

        Instruction skipCapture = null;
        if (post.Count > 0)
        {
            // Decide once, on entry, whether postconditions run; if not, skip the captures too.
            postOn = AddVariable(weaver.Types.BooleanReference);
            prologue.Add(Instruction.Create(OpCodes.Ldsfld, rt.CurrentLevel));
            prologue.Add(Instruction.Create(OpCodes.Ldc_I4_2));
            prologue.Add(Instruction.Create(OpCodes.Clt));
            prologue.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            prologue.Add(Instruction.Create(OpCodes.Ceq));
            prologue.Add(Instruction.Create(OpCodes.Stloc, postOn));
            skipCapture = Instruction.Create(OpCodes.Nop);
            prologue.Add(Instruction.Create(OpCodes.Ldloc, postOn));
            prologue.Add(Instruction.Create(OpCodes.Brfalse, skipCapture));
            var sources = post.SelectMany(c => c.Sources).ToList();
            foreach (var index in sources.Where(x => x.Kind == SourceKind.Argument).Select(x => x.Index).Distinct())
            {
                var target = method.Parameters[index];
                var copy = AddVariable(target.ParameterType);
                copies[index] = copy;
                prologue.Add(Instruction.Create(OpCodes.Ldarg, target));
                prologue.Add(Instruction.Create(OpCodes.Stloc, copy));
            }

            var oldTypes = sources.Where(x => x.Kind == SourceKind.Old)
                .GroupBy(x => x.OldOf.FullName).Select(g => g.First().OldOf).ToList();
            if (oldTypes.Count > 0)
            {
                // One shallow copy of the object, viewed as each type a postcondition asks for
                // (this class, a base class, or an interface).
                var clone = AddVariable(weaver.Types.ObjectReference);
                prologue.Add(Instruction.Create(OpCodes.Ldarg_0));
                prologue.Add(Instruction.Create(OpCodes.Call, rt.ObjectMemberwiseClone));
                prologue.Add(Instruction.Create(OpCodes.Stloc, clone));
                foreach (var oldOf in oldTypes)
                {
                    var variable = AddVariable(rt.Old.MakeGenericInstanceType(oldOf));
                    olds[oldOf.FullName] = variable;
                    prologue.Add(Instruction.Create(OpCodes.Ldloc, clone));
                    prologue.Add(Instruction.Create(OpCodes.Castclass, oldOf));
                    prologue.Add(Instruction.Create(OpCodes.Newobj, rt.OldCtor.MakeHostGeneric(oldOf)));
                    prologue.Add(Instruction.Create(OpCodes.Stloc, variable));
                }
            }

            prologue.Add(skipCapture);
        }

        // Redirect every return to the epilogue.
        if (ReturnsValue)
        {
            result = AddVariable(method.ReturnType);
        }

        var epilogueStart = Instruction.Create(OpCodes.Nop);
        var jump = useOuterTry ? OpCodes.Leave : OpCodes.Br;
        var il = body.GetILProcessor();
        foreach (var ret in body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList())
        {
            if (result != null)
            {
                ret.OpCode = OpCodes.Stloc;
                ret.Operand = result;
                il.InsertAfter(ret, Instruction.Create(jump, epilogueStart));
            }
            else
            {
                ret.OpCode = jump;
                ret.Operand = epilogueStart;
            }
        }

        foreach (var instruction in prologue)
        {
            il.InsertBefore(first, instruction);
        }

        ExceptionHandler outerHandler = null;
        if (useOuterTry)
        {
            var finallyStart = Instruction.Create(OpCodes.Ldarg_0);
            il.Append(finallyStart);
            il.Emit(OpCodes.Ldloc, outer);
            il.Emit(OpCodes.Call, rt.ExitObject);
            il.Emit(OpCodes.Endfinally);
            outerHandler = new ExceptionHandler(ExceptionHandlerType.Finally)
            {
                TryStart = tryStart,
                TryEnd = finallyStart,
                HandlerStart = finallyStart,
                HandlerEnd = epilogueStart,
            };
        }

        // Exit: postconditions and invariants, only reached on success.
        var epilogue = new List<Instruction> { epilogueStart };
        if (isTask && (post.Count > 0 || core != null))
        {
            EmitAsyncContinuation(epilogue);
        }
        else
        {
            if (post.Count > 0)
            {
                var skipPost = Instruction.Create(OpCodes.Nop);
                epilogue.Add(Instruction.Create(OpCodes.Ldloc, postOn));
                epilogue.Add(Instruction.Create(OpCodes.Brfalse, skipPost));
                Guarded(epilogue, handlers, list =>
                {
                    foreach (var contract in post)
                    {
                        EmitCheck(list, contract, LoadThis, LoadPostSource, rt.PostconditionFailed);
                    }
                });
                epilogue.Add(skipPost);
            }

            if (core != null)
            {
                EmitInvariantCheck(epilogue, handlers, isCtor ? "" : " on exit", LoadThis,
                    isCtor ? null : (Func<Instruction>)(() => Instruction.Create(OpCodes.Ldloc, outer)), virtualCall: !isCtor);
            }
        }

        if (result != null)
        {
            epilogue.Add(Instruction.Create(OpCodes.Ldloc, result));
        }

        epilogue.Add(Instruction.Create(OpCodes.Ret));
        foreach (var instruction in epilogue)
        {
            il.Append(instruction);
        }

        foreach (var handler in handlers)
        {
            body.ExceptionHandlers.Add(handler);
        }

        if (outerHandler != null)
        {
            body.ExceptionHandlers.Add(outerHandler);
        }

        body.OptimizeMacros();
    }

    // ------------------------------------------------------------ async

    /// <summary>
    /// Replaces the returned task with ContractRuntime.WhenCompleted(task, state, helper), where state
    /// carries this, the outermost flag, captured parameters and the Old snapshot, and helper is a
    /// generated static method that runs the exit checks.
    /// </summary>
    private void EmitAsyncContinuation(List<Instruction> epilogue)
    {
        var slots = new List<(VariableDefinition variable, TypeReference type)>();
        var copySlots = new Dictionary<int, int>();
        foreach (var pair in copies)
        {
            copySlots[pair.Key] = 3 + slots.Count;
            slots.Add((pair.Value, pair.Value.VariableType));
        }

        var oldSlots = new Dictionary<string, int>();
        foreach (var pair in olds)
        {
            oldSlots[pair.Key] = 3 + slots.Count;
            slots.Add((pair.Value, pair.Value.VariableType));
        }

        var helper = new MethodDefinition($"<DbC>After_{method.Name}_{weaver.NextHelperId()}",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, weaver.Types.VoidReference);
        var state = new ParameterDefinition("state", ParameterAttributes.None, rt.ObjectArray);
        helper.Parameters.Add(state);
        ParameterDefinition resultParam = null;
        if (taskResultType != null)
        {
            resultParam = new ParameterDefinition("result", ParameterAttributes.None, taskResultType);
            helper.Parameters.Add(resultParam);
        }

        var selfType = weaver.SelfType(type);
        IEnumerable<Instruction> LoadSlot(int index, TypeReference slotType)
        {
            yield return Instruction.Create(OpCodes.Ldarg_0);
            yield return Instruction.Create(OpCodes.Ldc_I4, index);
            yield return Instruction.Create(OpCodes.Ldelem_Ref);
            yield return Instruction.Create(OpCodes.Unbox_Any, slotType);
        }

        IEnumerable<Instruction> HelperThis() => method.IsStatic ? Enumerable.Empty<Instruction>() : LoadSlot(0, selfType);

        IEnumerable<Instruction> HelperSource(Source source)
        {
            switch (source.Kind)
            {
                case SourceKind.Old:
                    var oldIndex = oldSlots[source.OldOf.FullName];
                    return LoadSlot(oldIndex, slots[oldIndex - 3].type);
                case SourceKind.Argument:
                    var index = copySlots[source.Index];
                    return LoadSlot(index, slots[index - 3].type);
                case SourceKind.Self:
                    return LoadSlot(0, selfType);
                default:
                    return new[] { Instruction.Create(OpCodes.Ldarg, resultParam) };
            }
        }

        var helperBody = new List<Instruction>();
        var helperHandlers = new List<ExceptionHandler>();
        if (post.Count > 0)
        {
            var skipPost = Instruction.Create(OpCodes.Nop);
            helperBody.AddRange(LoadSlot(2, weaver.Types.BooleanReference));
            helperBody.Add(Instruction.Create(OpCodes.Brfalse, skipPost));
            Guarded(helperBody, helperHandlers, list =>
            {
                foreach (var contract in post)
                {
                    EmitCheck(list, contract, HelperThis, HelperSource, rt.PostconditionFailed);
                }
            });
            helperBody.Add(skipPost);
        }

        if (core != null)
        {
            var skip = Instruction.Create(OpCodes.Nop);
            helperBody.AddRange(LoadSlot(1, weaver.Types.BooleanReference));
            helperBody.Add(Instruction.Create(OpCodes.Brfalse, skip));
            EmitInvariantCheck(helperBody, helperHandlers, " after completion", HelperThis, null, virtualCall: true);
            helperBody.Add(skip);
        }

        helperBody.Add(Instruction.Create(OpCodes.Ret));
        foreach (var instruction in helperBody)
        {
            helper.Body.Instructions.Add(instruction);
        }

        foreach (var handler in helperHandlers)
        {
            helper.Body.ExceptionHandlers.Add(handler);
        }

        helper.Body.OptimizeMacros();
        type.Methods.Add(helper);

        // task = ContractRuntime.WhenCompleted(task, new object[] { ... }, helper);
        epilogue.Add(Instruction.Create(OpCodes.Ldloc, result));
        epilogue.Add(Instruction.Create(OpCodes.Ldc_I4, 3 + slots.Count));
        epilogue.Add(Instruction.Create(OpCodes.Newarr, weaver.Types.ObjectReference));
        void Store(int index, IEnumerable<Instruction> load, TypeReference valueType)
        {
            epilogue.Add(Instruction.Create(OpCodes.Dup));
            epilogue.Add(Instruction.Create(OpCodes.Ldc_I4, index));
            epilogue.AddRange(load);
            if (valueType.IsValueType || valueType.IsGenericParameter)
            {
                epilogue.Add(Instruction.Create(OpCodes.Box, valueType));
            }

            epilogue.Add(Instruction.Create(OpCodes.Stelem_Ref));
        }

        if (!method.IsStatic)
        {
            Store(0, new[] { Instruction.Create(OpCodes.Ldarg_0) }, selfType);
        }

        Store(1, outer != null ? new[] { Instruction.Create(OpCodes.Ldloc, outer) } : new[] { Instruction.Create(OpCodes.Ldc_I4_0) }, weaver.Types.BooleanReference);
        Store(2, postOn != null ? new[] { Instruction.Create(OpCodes.Ldloc, postOn) } : new[] { Instruction.Create(OpCodes.Ldc_I4_0) }, weaver.Types.BooleanReference);
        for (var i = 0; i < slots.Count; i++)
        {
            Store(3 + i, new[] { Instruction.Create(OpCodes.Ldloc, slots[i].variable) }, slots[i].type);
        }

        epilogue.Add(Instruction.Create(OpCodes.Ldnull));
        epilogue.Add(Instruction.Create(OpCodes.Ldftn, weaver.SelfRef(type, helper)));
        if (taskResultType == null)
        {
            var actionType = rt.Action1.MakeGenericInstanceType(rt.ObjectArray);
            epilogue.Add(Instruction.Create(OpCodes.Newobj, rt.Action1Ctor.MakeHostGeneric(actionType.GenericArguments.ToArray())));
            epilogue.Add(Instruction.Create(OpCodes.Call, rt.WhenCompleted));
        }
        else
        {
            epilogue.Add(Instruction.Create(OpCodes.Newobj, rt.Action2Ctor.MakeHostGeneric(rt.ObjectArray, taskResultType)));
            var whenCompleted = new GenericInstanceMethod(rt.WhenCompletedOfT);
            whenCompleted.GenericArguments.Add(taskResultType);
            epilogue.Add(Instruction.Create(OpCodes.Call, whenCompleted));
        }

        epilogue.Add(Instruction.Create(OpCodes.Stloc, result));
    }

    // ------------------------------------------------------------ helpers

    private VariableDefinition AddVariable(TypeReference variableType)
    {
        var variable = new VariableDefinition(variableType);
        body.Variables.Add(variable);
        return variable;
    }

    private IEnumerable<Instruction> LoadThis() =>
        method.IsStatic ? Enumerable.Empty<Instruction>() : new[] { Instruction.Create(OpCodes.Ldarg_0) };

    private IEnumerable<Instruction> LoadPreSource(Source source)
    {
        switch (source.Kind)
        {
            case SourceKind.Argument:
                return new[] { Instruction.Create(OpCodes.Ldarg, method.Parameters[source.Index]) };
            case SourceKind.Self:
                return LoadThis();
            default:
                throw new InvalidOperationException("Preconditions cannot use result or Old<T>.");
        }
    }

    private IEnumerable<Instruction> LoadPostSource(Source source)
    {
        switch (source.Kind)
        {
            case SourceKind.Argument:
                return new[] { Instruction.Create(OpCodes.Ldloc, copies[source.Index]) };
            case SourceKind.Old:
                return new[] { Instruction.Create(OpCodes.Ldloc, olds[source.OldOf.FullName]) };
            case SourceKind.Self:
                return LoadThis();
            default:
                return new[] { Instruction.Create(OpCodes.Ldloc, result) };
        }
    }

    /// <summary>if (!contract(args)) ContractRuntime.XFailed(member, display);</summary>
    private void EmitCheck(List<Instruction> list, ContractRef contract,
        Func<IEnumerable<Instruction>> loadThis, Func<Source, IEnumerable<Instruction>> loadSource, MethodReference fail)
    {
        var next = Instruction.Create(OpCodes.Nop);
        if (contract.Callee.HasThis)
        {
            list.AddRange(loadThis());
        }

        foreach (var source in contract.Sources)
        {
            list.AddRange(loadSource(source));
        }

        list.Add(Instruction.Create(contract.CallVirtual ? OpCodes.Callvirt : OpCodes.Call, contract.Callee));
        list.Add(Instruction.Create(OpCodes.Brtrue, next));
        list.Add(Instruction.Create(OpCodes.Ldstr, member));
        list.Add(Instruction.Create(OpCodes.Ldstr, contract.Display));
        list.Add(Instruction.Create(OpCodes.Call, fail));
        list.Add(next);
    }

    private void EmitInvariantCheck(List<Instruction> list, List<ExceptionHandler> handlers, string when,
        Func<IEnumerable<Instruction>> loadThis, Func<Instruction> loadCondition, bool virtualCall)
    {
        var skip = Instruction.Create(OpCodes.Nop);
        EmitLevelGate(list, 3, skip);
        if (loadCondition != null)
        {
            list.Add(loadCondition());
            list.Add(Instruction.Create(OpCodes.Brfalse, skip));
        }

        Guarded(list, handlers, inner =>
        {
            inner.AddRange(loadThis());
            inner.Add(Instruction.Create(OpCodes.Ldstr, member + when));
            inner.Add(Instruction.Create(virtualCall ? OpCodes.Callvirt : OpCodes.Call, weaver.SelfRef(type, core)));
        });
        list.Add(skip);
    }

    /// <summary>if (ContractRuntime.CurrentLevel &lt; level) goto skip;</summary>
    private void EmitLevelGate(List<Instruction> list, int minimum, Instruction skip)
    {
        list.Add(Instruction.Create(OpCodes.Ldsfld, rt.CurrentLevel));
        list.Add(Instruction.Create(OpCodes.Ldc_I4, minimum));
        list.Add(Instruction.Create(OpCodes.Blt, skip));
    }

    /// <summary>
    /// if (ContractRuntime.BeginCheck()) { try { checks } finally { ContractRuntime.EndCheck(); } }
    /// so contracts are never checked while another contract is being evaluated.
    /// </summary>
    private void Guarded(List<Instruction> list, List<ExceptionHandler> handlers, Action<List<Instruction>> emitChecks)
    {
        var end = Instruction.Create(OpCodes.Nop);
        var tryStart = Instruction.Create(OpCodes.Nop);
        var finallyStart = Instruction.Create(OpCodes.Call, rt.EndCheck);
        list.Add(Instruction.Create(OpCodes.Call, rt.BeginCheck));
        list.Add(Instruction.Create(OpCodes.Brfalse, end));
        list.Add(tryStart);
        emitChecks(list);
        list.Add(Instruction.Create(OpCodes.Leave, end));
        list.Add(finallyStart);
        list.Add(Instruction.Create(OpCodes.Endfinally));
        list.Add(end);
        handlers.Add(new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = tryStart,
            TryEnd = finallyStart,
            HandlerStart = finallyStart,
            HandlerEnd = end,
        });
    }
}

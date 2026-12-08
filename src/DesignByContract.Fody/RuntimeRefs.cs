using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Rocks;

/// <summary>Imported references to DesignByContract runtime helpers and BCL members.</summary>
internal sealed class RuntimeRefs
{
    public RuntimeRefs(ModuleWeaver weaver)
    {
        var module = weaver.Module;
        var runtime = weaver.FindTypeDef("DesignByContract.ContractRuntime");
        MethodReference Get(string name) => module.ImportReference(runtime.Methods.Single(m => m.Name == name));

        BeginCheck = Get("BeginCheck");
        CurrentLevel = module.ImportReference(runtime.Fields.Single(f => f.Name == "CurrentLevel"));
        EndCheck = Get("EndCheck");
        EnterObject = Get("EnterObject");
        ExitObject = Get("ExitObject");
        PreconditionFailed = Get("PreconditionFailed");
        PostconditionFailed = Get("PostconditionFailed");
        InvariantFailed = Get("InvariantFailed");
        WhenCompleted = module.ImportReference(runtime.Methods.Single(m => m.Name == "WhenCompleted" && !m.HasGenericParameters));
        WhenCompletedOfT = module.ImportReference(runtime.Methods.Single(m => m.Name == "WhenCompleted" && m.HasGenericParameters));

        Old = module.ImportReference(weaver.FindTypeDef("DesignByContract.Old`1"));
        OldCtor = module.ImportReference(weaver.FindTypeDef("DesignByContract.Old`1").Methods.Single(m => m.IsConstructor && !m.IsStatic));

        var obj = weaver.FindTypeDef("System.Object");
        ObjectMemberwiseClone = module.ImportReference(obj.Methods.Single(m => m.Name == "MemberwiseClone"));

        var action1 = weaver.FindTypeDef("System.Action`1");
        var action2 = weaver.FindTypeDef("System.Action`2");
        Action1 = module.ImportReference(action1);
        Action2 = module.ImportReference(action2);
        Action1Ctor = module.ImportReference(action1.Methods.Single(m => m.IsConstructor));
        Action2Ctor = module.ImportReference(action2.Methods.Single(m => m.IsConstructor));
        ObjectArray = module.TypeSystem.Object.MakeArrayType();
    }

    public MethodReference BeginCheck { get; }
    public FieldReference CurrentLevel { get; }
    public MethodReference EndCheck { get; }
    public MethodReference EnterObject { get; }
    public MethodReference ExitObject { get; }
    public MethodReference PreconditionFailed { get; }
    public MethodReference PostconditionFailed { get; }
    public MethodReference InvariantFailed { get; }
    public MethodReference WhenCompleted { get; }
    public MethodReference WhenCompletedOfT { get; }
    public TypeReference Old { get; }
    public MethodReference OldCtor { get; }
    public MethodReference ObjectMemberwiseClone { get; }
    public TypeReference Action1 { get; }
    public TypeReference Action2 { get; }
    public MethodReference Action1Ctor { get; }
    public MethodReference Action2Ctor { get; }
    public TypeReference ObjectArray { get; }
}

internal static class CecilExtensions
{
    /// <summary>Rebinds a method reference to a generic instance of its declaring type.</summary>
    public static MethodReference MakeHostGeneric(this MethodReference self, params TypeReference[] arguments)
    {
        var reference = new MethodReference(self.Name, self.ReturnType)
        {
            DeclaringType = self.DeclaringType.MakeGenericInstanceType(arguments),
            HasThis = self.HasThis,
            ExplicitThis = self.ExplicitThis,
            CallingConvention = self.CallingConvention,
        };

        foreach (var parameter in self.Parameters)
        {
            reference.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        }

        foreach (var genericParameter in self.GenericParameters)
        {
            reference.GenericParameters.Add(new GenericParameter(genericParameter.Name, reference));
        }

        return reference;
    }
}

using System;

namespace DesignByContract
{
    /// <summary>The kind of contract that was violated.</summary>
    public enum ContractKind
    {
        Precondition,
        Postcondition,
        Invariant,
    }

    /// <summary>
    /// Thrown when a contract is violated. A contract violation is always a bug: do not catch this
    /// exception to drive program logic. Use ordinary validation for expected bad input.
    /// </summary>
    public class ContractViolationException : Exception
    {
        public ContractViolationException(ContractKind kind, string typeName, string methodName, string member, string contract)
            : base($"{Describe(kind)} '{contract}' failed in {member}. {Blame(kind)}")
        {
            Kind = kind;
            TypeName = typeName;
            MethodName = methodName;
            Member = member;
            Contract = contract;
        }

        /// <summary>Which kind of contract failed.</summary>
        public ContractKind Kind { get; }

        /// <summary>The full name of the class whose method was running, e.g. <c>Billing.BankAccount</c>.</summary>
        public string TypeName { get; }

        /// <summary>The method's name, e.g. <c>Deposit</c> (<c>.ctor</c> for constructors).</summary>
        public string MethodName { get; }

        /// <summary>
        /// A readable description of where it failed, e.g. <c>BankAccount.Deposit(Decimal)</c>, with
        /// " on entry", " on exit" or " after completion" for invariants.
        /// </summary>
        public string Member { get; }

        /// <summary>The contract that was false: the expression as written, or the contract method's name.</summary>
        public string Contract { get; }

        private static string Describe(ContractKind kind) => kind switch
        {
            ContractKind.Precondition => "Precondition",
            ContractKind.Postcondition => "Postcondition",
            _ => "Invariant",
        };

        private static string Blame(ContractKind kind) => kind switch
        {
            ContractKind.Precondition => "The caller has a bug.",
            _ => "The implementation has a bug.",
        };
    }

    /// <summary>Thrown when a <see cref="RequiresAttribute"/> contract fails.</summary>
    public sealed class PreconditionViolationException : ContractViolationException
    {
        public PreconditionViolationException(string typeName, string methodName, string member, string contract)
            : base(ContractKind.Precondition, typeName, methodName, member, contract) { }
    }

    /// <summary>Thrown when an <see cref="EnsuresAttribute"/> contract fails.</summary>
    public sealed class PostconditionViolationException : ContractViolationException
    {
        public PostconditionViolationException(string typeName, string methodName, string member, string contract)
            : base(ContractKind.Postcondition, typeName, methodName, member, contract) { }
    }

    /// <summary>Thrown when an <see cref="InvariantAttribute"/> contract fails.</summary>
    public sealed class InvariantViolationException : ContractViolationException
    {
        public InvariantViolationException(string typeName, string methodName, string member, string contract)
            : base(ContractKind.Invariant, typeName, methodName, member, contract) { }
    }
}

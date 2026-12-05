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
        public ContractViolationException(ContractKind kind, string member, string contract)
            : base($"{Describe(kind)} '{contract}' failed in {member}. {Blame(kind)}")
        {
            Kind = kind;
            Member = member;
            Contract = contract;
        }

        /// <summary>Which kind of contract failed.</summary>
        public ContractKind Kind { get; }

        /// <summary>The method, constructor or type whose contract failed.</summary>
        public string Member { get; }

        /// <summary>The name of the contract method that returned false.</summary>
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
        public PreconditionViolationException(string member, string contract)
            : base(ContractKind.Precondition, member, contract) { }
    }

    /// <summary>Thrown when an <see cref="EnsuresAttribute"/> contract fails.</summary>
    public sealed class PostconditionViolationException : ContractViolationException
    {
        public PostconditionViolationException(string member, string contract)
            : base(ContractKind.Postcondition, member, contract) { }
    }

    /// <summary>Thrown when an <see cref="InvariantAttribute"/> contract fails.</summary>
    public sealed class InvariantViolationException : ContractViolationException
    {
        public InvariantViolationException(string member, string contract)
            : base(ContractKind.Invariant, member, contract) { }
    }
}

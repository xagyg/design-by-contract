# Design By Contract for .NET

Design by Contract for .NET, in the style of Eiffel. You write preconditions, postconditions and class
invariants as ordinary C# methods. A Roslyn analyzer checks them at compile time, and a Fody weaver
inserts the checks into your assembly at build time.

Contracts describe **correctness**: a violation is always a bug in the caller (precondition) or in the
implementation (postcondition, invariant). Business rules and input validation stay ordinary code that
returns errors. There is one kind of contract and one switch to decide how much of it is checked.

## Install

Building it yourself? See [Build from source](#build-from-source).

Until the package is on nuget.org, add the folder that holds the `.nupkg` (the repository's
`artifacts` folder after a build) as a package source, once per machine, then reference it:

```
dotnet nuget add source <path-to-repo>/artifacts -n dbc-local
```

Projects inside this repository need no setup: its `nuget.config` already points at `./artifacts`.

```xml
<ItemGroup>
  <PackageReference Include="DesignByContract" Version="1.1.0" />
</ItemGroup>
```

That one package contains everything:

| Part | Where it runs |
|---|---|
| `[Requires]`, `[Ensures]`, `[Invariant]`, `[SkipInvariant]`, `Old<T>`, the exceptions and a small runtime | Your app, at run time |
| Roslyn analyzer and source generator (DBC001 to DBC013) | The compiler |
| Fody weaver | Your build only. Projects that reference your library get the runtime, but are not woven themselves. |

Fody creates `FodyWeavers.xml` on the first build; it should contain `<DesignByContract />`.

## Write contracts

There are two ways to write a contract, and you can mix them on the same method.

### Expressions (on a `partial` class)

```csharp
using DesignByContract;

[Invariant("Balance >= -OverdraftLimit")]
public partial class BankAccount
{
    public decimal Balance { get; private set; }
    public decimal OverdraftLimit { get; }

    [Requires("amount > 0")]
    [Ensures("Balance == old.Balance + amount")]
    public void Deposit(decimal amount) => Balance += amount;

    [Ensures("result == Balance")]
    public decimal GetBalance() => Balance;
}
```

In an expression you can use the method's parameters (values as passed in), any member of the class,
`old` (in `[Ensures]`: the object as it was on entry) and `result` (in `[Ensures]`: the return value,
or `T` for `Task<T>`). Class-level `[Invariant("...")]` declares an invariant.

These strings are **still compile-time checked**. A source generator turns each expression into a hidden
method on the partial class, so a typo or a type error is an ordinary compiler error, reported at the
right place inside the attribute's string:

```
BankAccount.cs(5,18): error CS0103: The name 'Balanse' does not exist in the current context
```

What strings don't get: rename refactorings and Find References don't look inside them.

### Named contract methods

```csharp
public class Invoice
{
    [Requires(nameof(AmountPositive))]
    [Ensures(nameof(TotalIncreasedByAmount))]
    public void AddLine(string description, decimal amount) { ... }

    private static bool AmountPositive(decimal amount) => amount > 0;
    private bool TotalIncreasedByAmount(decimal amount, Old<Invoice> old) => Total == old.Value.Total + amount;

    [Invariant]
    private bool TotalIsSumOfLines() => Total == lines.Sum(l => l.Amount);
}
```

Use these for longer logic, for contracts you want to reuse or call yourself, or when the class can't be partial.

### Method name or expression?

* `nameof(X)` always names a method (DBC001 if `X` is not a method).
* A string that is a single identifier naming a method on the class, such as `"CanWithdraw"`, names that
  method (with a DBC006 suggestion to use `nameof`).
* Every other string is an expression. That includes a single identifier that is not a method,
  such as `"IsOpen"` for a `bool` property.

**Named contract method parameters** are matched by name and type:

* `[Requires]`: any by-value parameters of the guarded method.
* `[Ensures]`: the same, with the values **as they were passed in**; plus `result` (the return value, or
  `T` for `Task<T>`); plus one `Old<ThisType>`, a snapshot of the object taken on entry.
* A contract on a static method or a constructor precondition must be a static method (an expression there can only use parameters and static members).
* Contract methods must return `bool`, be non-generic and not overloaded. Any visibility works; keep them private.

**`Old<T>` is a shallow copy** (`MemberwiseClone`). Value-type fields, strings and records keep their old
values; a mutable collection is shared with the live object. Keep a count or an immutable value if 
a postcondition needs to compare the collection's state before and after the method call.

## Interfaces, abstract and virtual members

Contracts are inherited. Put them where the API is defined and every implementation is checked:

```csharp
public interface IAccount
{
    decimal Balance { get; }

    [Requires("amount > 0")]
    [Ensures("Balance == old.Balance + amount")]
    void Deposit(decimal amount);

    [Requires(nameof(CanWithdraw))]
    void Withdraw(decimal amount);

    bool CanWithdraw(decimal amount);
}

public class Account : IAccount   // no attributes needed here
{
    public decimal Balance { get; private set; }
    public void Deposit(decimal value) => Balance += value;   // renamed parameter is fine
    ...
}
```

* **Interfaces:** `[Requires]`/`[Ensures]` on an interface method are checked in every class that
  implements it, implicitly or explicitly, in any assembly. The interface does not need to be partial.
  Expressions may use the method's parameters, the interface's own members, `old` and `result`.
  A named contract must be a member of the interface.
* **Abstract and virtual methods:** an override is checked against the contracts of every method it
  overrides, all the way up, plus those of any interface method they implement.
* **Adding contracts in an override or implementation:** extra `[Ensures]` are allowed and are combined
  with the inherited ones (all must hold). Extra `[Requires]` are not: callers that only know the base type
  or interface could not satisfy them. That is error DBC012 when the base or interface member has
  contracts, and warning DBC013 when it has none (for example a framework interface).
* Parameters are matched by position, so an implementation may rename them.
* `old` in an inherited postcondition is the snapshot seen as the type that declared the contract.

To let overrides in other assemblies call them, the weaver makes the contract methods of virtual and
abstract members `protected internal` (private ones are otherwise unchanged).

## Invariants: where they are checked

You never call an `[Invariant]` method. The weaver checks every invariant of the class, plus those of
woven base classes:

* at the end of every constructor;
* on entry to and on successful exit from every **public instance method and property setter**.

Not checked: getters, private/internal/protected methods, static methods, `ToString`/`Equals`/`GetHashCode`,
contract methods themselves, members marked `[SkipInvariant]`, and calls an object makes on itself
(`Transfer` calling `this.Withdraw` checks once, at the outer call). If a method throws, its exit checks
are skipped; a broken object is then caught on entry to its next public call.

While a contract is being evaluated, no other contracts are checked (so an invariant can call public methods).

## Choose the check level

There are two switches. The build-time level decides which checks are woven into an assembly at all.
The runtime level can turn woven checks off, or back on, while the program runs. The checks that
run are the lower of the two.

### At build time

One MSBuild property per project, as in Eiffel:

```xml
<PropertyGroup>
  <ContractLevel>All</ContractLevel>                    <!-- default -->
  <ContractLevel Condition="'$(Configuration)' == 'Release'">Preconditions</ContractLevel>
</PropertyGroup>
```

| Level | Checks woven |
|---|---|
| `None` | nothing (zero cost) |
| `Preconditions` | `[Requires]` |
| `PreAndPost` | `[Requires]`, `[Ensures]` |
| `All` | `[Requires]`, `[Ensures]`, `[Invariant]` |

Unchecked contracts are not in the IL at all. The level is also exposed as a compilation symbol
(`DBC_LEVEL_ALL`, `DBC_LEVEL_PRECONDITIONS`, ...).

### At run time

`ContractSettings.Level` uses the same four values and applies to every assembly in the process. It
defaults to `All`, so out of the box each assembly runs exactly what it was built with. It can lower
the level but never raise it above the build level: checks that weren't woven can't be turned on.

```csharp
// In code, at any time; takes effect for the next check.
ContractSettings.Level = ContractLevel.Preconditions;

// From appsettings.json ("DesignByContract": { "Level": "Preconditions" }) or any other source,
// without a dependency on Microsoft.Extensions.Configuration:
ContractSettings.Configure(key => builder.Configuration[key]);
```

Or set the environment variable `DBC_CONTRACT_LEVEL` (`None`, `Preconditions`, `PreAndPost`, `All`)
before the process starts. An unrecognised value there is ignored; an unrecognised value passed to
`Configure` throws `FormatException`.

Each woven check first reads one static field, so a check that is off costs almost nothing. Whether a
method's postconditions run is decided on entry: when they are off, the parameters and the `Old`
snapshot are not captured either.

## Async methods

For methods returning `Task` or `Task<T>`, preconditions and the entry invariant run synchronously,
before the task is returned. Postconditions and the exit invariant run when the task completes
successfully, and a violation faults the returned task.

## Violations

`PreconditionViolationException`, `PostconditionViolationException` and `InvariantViolationException`
derive from `ContractViolationException`. Exceptions are the only way violations are reported. Each one has:

| Property | Example |
|---|---|
| `Kind` | `ContractKind.Precondition` |
| `TypeName` | `Billing.BankAccount` |
| `MethodName` | `Deposit` (`.ctor` for constructors) |
| `Member` | `BankAccount.Deposit(Decimal)`, plus ` on entry` / ` on exit` / ` after completion` for invariants |
| `Contract` | `amount > 0` (the expression), or the contract method's name |

```
Precondition 'amount > 0' failed in BankAccount.Deposit(Decimal). The caller has a bug.
```

Do not catch these to drive program logic.

## Analyzer diagnostics

| Id | Meaning |
|---|---|
| DBC001 | Contract method not found on the type |
| DBC002 | Contract method does not return `bool` |
| DBC003 | Contract parameter does not match (name/type), or `result` used where there is none |
| DBC004 | `[Invariant]` must be a parameterless, non-generic instance method of a class returning `bool` |
| DBC005 | Contract must be static (static method, or constructor precondition) |
| DBC006 | Warning: use `nameof(...)` instead of a string |
| DBC007 | Contract method is overloaded or generic |
| DBC008 | Bad `Old<T>`: wrong `T`, used twice, in a precondition, or on a static method/constructor |
| DBC009 | Contracts on structs or static interface members |
| DBC010 | Expression contract on a class that is not `partial` (the class and any class containing it) |
| DBC011 | Expression contract on a generic method (use a named contract method) |
| DBC012 | An override or implementation adds a precondition to a member that has contracts |
| DBC013 | Warning: an override or implementation adds a precondition to a member without contracts |

## Limitations (v1)

* Contracts are checked in classes only. Structs that implement a contracted interface are not checked,
  and neither are default interface method bodies.
* Inherited contracts come only from base classes and interfaces in assemblies built with this package.
* A class that gets an interface method's implementation from its base class (the base does not
  implement the interface itself) is not checked for that interface's contracts.
* Expression contracts need the .NET 8 SDK or Visual Studio 17.8 or later (Roslyn 4.8 source generators).
* Postconditions/invariants on *generic* async methods are rejected by the weaver.
* `ref`/`out` parameters cannot be used in contracts.
* `ValueTask` methods are treated as ordinary methods (postconditions run when the method returns).
* Invariants are inherited only from base classes in assemblies that were also woven.

## Build from source

```bash
./build.sh     # or .\build.ps1 on Windows: packs the package to ./artifacts, then runs the analyzer and weaving tests
```

* `src/DesignByContract` the package (runtime plus `build/` files); it packs the analyzer and weaver from the two projects next to it
* `samples/Billing` Invoice, BankAccount and SavingsAccount
* `tests/DesignByContract.Tests` weaving tests against the packed package
* `tests/DesignByContract.Analyzers.Tests` analyzer tests

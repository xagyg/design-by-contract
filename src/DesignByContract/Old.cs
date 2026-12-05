namespace DesignByContract
{
    /// <summary>
    /// A snapshot of the object taken just before the method ran, for use in postconditions.
    /// The snapshot is a shallow copy (<c>MemberwiseClone</c>): fields of value types and immutable
    /// references (strings, decimals, records) keep their old values, but a mutable collection is
    /// shared with the live object. Capture such values in a field of an immutable type if you need
    /// their old state.
    /// </summary>
    public readonly struct Old<T>
    {
        public Old(T value) => Value = value;

        /// <summary>The object as it was on entry to the method.</summary>
        public T Value { get; }

        public static implicit operator T(Old<T> old) => old.Value;
    }
}

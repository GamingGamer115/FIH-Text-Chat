// CompilerServices.cs
//
// The game's CoreModule.dll (Cpp2IL artifact) defines the NullableAttribute type
// but strips its constructor from the metadata. Roslyn still emits [Nullable]
// attributes on lambda / async state machines, so it needs to call
// NullableAttribute..ctor(byte) — which it can't find — producing CS0656.
//
// Defining these attributes locally in the mod source gives Roslyn a valid
// constructor to emit against, bypassing the broken interop assembly entirely.
// This is the standard workaround when the target framework assembly lacks
// the required compiler-internal type.

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.All, Inherited = false)]
    internal sealed class NullableAttribute : System.Attribute
    {
        public NullableAttribute(byte nullability) { }
        public NullableAttribute(byte[] nullability) { }
    }

    [AttributeUsage(AttributeTargets.All, Inherited = false)]
    internal sealed class NullableContextAttribute : System.Attribute
    {
        public NullableContextAttribute(byte warningLevel) { }
    }
}

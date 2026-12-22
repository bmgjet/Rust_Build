using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Unity.Collections stand-ins so ported terrain code (TerrainMap<T>.src/dst etc.) compiles nearly verbatim.
// NativeArray<T> is a thin struct over a managed T[]; equality is reference equality of the backing array.
namespace Unity.Collections
{
    public enum Allocator { Invalid, None, Temp, TempJob, Persistent }
    public enum NativeArrayOptions { UninitializedMemory, ClearMemory }

    public struct NativeArray<T> : IEnumerable<T>, IEquatable<NativeArray<T>>, IDisposable where T : struct
    {
        internal T[] m_Array;

        public NativeArray(int length, Allocator allocator, NativeArrayOptions options = NativeArrayOptions.ClearMemory) { m_Array = new T[length]; }
        public NativeArray(T[] array, Allocator allocator) { m_Array = (T[])array.Clone(); }
        public NativeArray(NativeArray<T> other, Allocator allocator) { m_Array = (T[])other.m_Array.Clone(); }
        /// <summary>Wraps an existing managed array without copying (shim-only helper).</summary>
        public static NativeArray<T> Wrap(T[] array) => new NativeArray<T> { m_Array = array };

        public bool IsCreated => m_Array != null;
        public int Length => m_Array?.Length ?? 0;
        public T this[int i] { get => m_Array[i]; set => m_Array[i] = value; }
        /// <summary>The backing managed array (shim-only).</summary>
        public T[] Array => m_Array;

        public void Dispose() { /* GC-managed; keep reference so src==dst aliasing semantics stay intact */ }
        public void CopyFrom(NativeArray<T> src) => System.Array.Copy(src.m_Array, m_Array, m_Array.Length);
        public void CopyFrom(T[] src) => System.Array.Copy(src, m_Array, m_Array.Length);
        public void CopyTo(T[] dst) => System.Array.Copy(m_Array, dst, m_Array.Length);
        public T[] ToArray() => (T[])m_Array.Clone();
        public ReadOnly AsReadOnly() => new ReadOnly(m_Array);
        public Span<T> AsSpan() => m_Array;

        public NativeArray<U> Reinterpret<U>(int expectedTypeSize) where U : struct
        {
            // only byte views are needed (ToByteArray/FromByteArray); materialise a copy
            if (typeof(U) == typeof(byte))
            {
                byte[] b = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(m_Array)).ToArray();
                return new NativeArray<U> { m_Array = (U[])(object)b };
            }
            throw new NotSupportedException("Reinterpret to " + typeof(U).Name);
        }

        public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)m_Array).GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => m_Array.GetEnumerator();
        public bool Equals(NativeArray<T> o) => ReferenceEquals(m_Array, o.m_Array);
        public override bool Equals(object o) => o is NativeArray<T> n && Equals(n);
        public override int GetHashCode() => m_Array?.GetHashCode() ?? 0;
        public static bool operator ==(NativeArray<T> a, NativeArray<T> b) => a.Equals(b);
        public static bool operator !=(NativeArray<T> a, NativeArray<T> b) => !a.Equals(b);

        public readonly struct ReadOnly : IEnumerable<T>
        {
            readonly T[] a;
            internal ReadOnly(T[] a) { this.a = a; }
            public T this[int i] => a[i];
            public int Length => a.Length;
            public bool IsCreated => a != null;
            public T[] ToArray() => (T[])a.Clone();
            public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)a).GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => a.GetEnumerator();
        }
    }

    public static class NativeArrayShimEx
    {
        /// <summary>Pins the backing array for the duration of a native call.</summary>
        public static GCHandle Pin<T>(this NativeArray<T> a) where T : struct => GCHandle.Alloc(a.m_Array, GCHandleType.Pinned);
    }
}

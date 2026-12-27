// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Buffers;
using System.Collections.Generic;

namespace IronPython.Runtime {
    /// <summary>
    ///   Base class for buffers over a contiguous block of memory.
    /// </summary>
    /// <remarks>
    ///   It implements the members of <see cref="IPythonBuffer"/> that describe the structure of the data.
    ///   Unless overridden, the data is a one-dimensional sequence of unsigned bytes.
    /// </remarks>
    public abstract class ContiguousBuffer : IPythonBuffer {
        private readonly BufferFlags _flags;

        /// <summary>
        ///   Initializes the buffer.
        /// </summary>
        /// <param name="flags">
        ///   The flags with which the buffer has been requested. They decide whether the format is reported.
        /// </param>
        protected ContiguousBuffer(BufferFlags flags) => _flags = flags;

        /// <inheritdoc/>
        public abstract void Dispose();

        /// <inheritdoc/>
        public abstract object Object { get; }

        /// <inheritdoc/>
        public abstract bool IsReadOnly { get; }

        /// <inheritdoc/>
        public abstract ReadOnlySpan<byte> AsReadOnlySpan();

        /// <inheritdoc/>
        public abstract Span<byte> AsSpan();

        /// <inheritdoc/>
        public abstract MemoryHandle Pin();

        /// <inheritdoc/>
        public abstract int ItemCount { get; }

        /// <inheritdoc/>
        public virtual int ItemSize => 1;

        /// <summary>
        ///   Format of a single item, reported by <see cref="Format"/> if the consumer has requested it.
        /// </summary>
        protected virtual string ItemFormat => "B";

        /// <inheritdoc/>
        public string? Format => _flags.HasFlag(BufferFlags.Format) ? ItemFormat : null;

        /// <inheritdoc/>
        public virtual int NumOfDims => 1;

        /// <inheritdoc/>
        public virtual IReadOnlyList<int>? Shape => null;

        int IPythonBuffer.Offset => 0;

        IReadOnlyList<int>? IPythonBuffer.Strides => null;

        IReadOnlyList<int>? IPythonBuffer.SubOffsets => null;
    }
}

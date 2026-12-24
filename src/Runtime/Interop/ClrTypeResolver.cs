using System;
using System.Runtime.CompilerServices;

namespace AuroraScript.Runtime.Interop
{
    /// <summary>
    /// Shares descriptors across engines without keeping collectible CLR types alive.
    /// </summary>
    internal static class ClrTypeResolver
    {
        private static readonly ConditionalWeakTable<Type, ClrTypeDescriptor> Descriptors = new();

        /// <summary>
        /// Resolves the <see cref="ClrTypeDescriptor"/> for the specified .NET type,
        /// creating and caching it if it doesn't already exist.
        /// </summary>
        /// <param name="type">The .NET type to resolve.</param>
        /// <param name="descriptor">When this method returns, contains the descriptor for the type.</param>
        /// <returns>True if the type was successfully resolved; otherwise, false.</returns>
        public static bool ResolveType(Type type, out ClrTypeDescriptor descriptor)
        {
            if (type == null)
            {
                descriptor = null;
                return false;
            }

            if (!Descriptors.TryGetValue(type, out descriptor))
                descriptor = GetOrCreateDescriptor(type);
            return true;
        }

        private static ClrTypeDescriptor GetOrCreateDescriptor(Type type)
        {
            // Serialize misses so competing factories don't allocate duplicate member caches.
            lock (Descriptors)
            {
                if (Descriptors.TryGetValue(type, out var descriptor)) return descriptor;
                descriptor = new ClrTypeDescriptor(type);
                Descriptors.Add(type, descriptor);
                return descriptor;
            }
        }
    }
}

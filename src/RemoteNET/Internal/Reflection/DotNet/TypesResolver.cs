using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace RemoteNET.Internal.Reflection.DotNet
{
    /// <summary>
    /// Resolves local and remote types. Contains a cache so the same TypeFullName object is returned for different
    /// resolutions for the same remote type. Every app has its own: two targets can have different types with the same name.
    /// </summary>
    public class TypesResolver
    {
        private readonly Dictionary<Tuple<string, string>, Type> _cache = new Dictionary<Tuple<string, string>, Type>();

        public void RegisterType(Type type)
            => RegisterType(type.Assembly.GetName().Name, type.FullName, type);

        public void RegisterType(string assemblyName, string typeFullName, Type type)
        {
            _cache[new Tuple<string, string>(assemblyName, typeFullName)] = type;
        }

        public Type Resolve(string assemblyName, string typeFullName)
        {
            // Start by searching cache
            if (_cache.TryGetValue(new Tuple<string, string>(assemblyName, typeFullName), out Type resolvedType))
            {
                return resolvedType;
            }

            // Search for locally available types
            // EXCEPT for enums because that breaks RemoteEnum
            IEnumerable<Assembly> assemblies = AppDomain.CurrentDomain.GetAssemblies();
            // Filter assemblies but avoid filtering for "mscorlib" because it's the devil
            if (assemblyName?.Equals("mscorlib") == false)
            {
                assemblies = assemblies.Where(assm => assm.FullName.Contains(assemblyName ?? ""));
            }
            foreach (Assembly assembly in assemblies)
            {
                resolvedType = assembly.GetType(typeFullName);
                if (resolvedType != null)
                {
                    // Found the type!
                    // But retreat if it's an enum (and get remote proxy of it instead)
                    if (resolvedType.IsEnum)
                    {
                        resolvedType = null;
                    }
                    break;
                }
            }

            if (resolvedType != null && resolvedType is RemoteType)
            {
                RegisterType(assemblyName, typeFullName, resolvedType);
            }
            return resolvedType;
        }
    }
}

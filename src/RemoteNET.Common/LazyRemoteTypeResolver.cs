using System;

namespace RemoteNET.Common
{
    public class LazyRemoteParameterResolver
    {
        public LazyRemoteTypeResolver TypeResolver { get; set; }
        public string Name { get; set; }

        public LazyRemoteParameterResolver(LazyRemoteTypeResolver typeResolver, string name)
        {
            TypeResolver = typeResolver;
            Name = name;
        }

        public override string ToString()
        {
            return $"{TypeResolver.TypeFullName} {Name}";
        }
    }


    public class LazyRemoteTypeResolver
    {
        private Lazy<Type> _factory;
        private string _beforeDumpingTypeName;
        private string _beforeDumpingFullTypeName;
        private string _beforeDumpingAssemblyName;
        private Type _resolved;

        public string Assembly => _resolved?.Assembly?.FullName ?? _beforeDumpingAssemblyName;
        public string TypeFullName => _resolved?.FullName ?? _beforeDumpingFullTypeName;
        public string TypeName => _resolved?.Name ?? _beforeDumpingTypeName;

        /// <summary>
        /// The type name exactly as the diver dumped it (for native targets, the demangled C++ name such as
        /// "uint8_t*"), even after the type has been resolved to a .NET <see cref="Type"/>. The diver matches hook
        /// requests against these names, so resolving a parameter's type must not change what we send back.
        /// </summary>
        public string RawTypeFullName => _beforeDumpingFullTypeName ?? _resolved?.FullName;

        public Type Value
        {
            get
            {
                _resolved ??= _factory.Value;
                return _resolved;
            }
        }

        public LazyRemoteTypeResolver(Lazy<Type> factory, string assembly, string fullTypeFullName, string typeName)
        {
            _factory = factory;
            _beforeDumpingAssemblyName = assembly;
            _beforeDumpingFullTypeName = fullTypeFullName;
            _beforeDumpingTypeName = typeName;
        }

        public LazyRemoteTypeResolver(Type resolved)
        {
            _resolved = resolved;
        }
    }
}
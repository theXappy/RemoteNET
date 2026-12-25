using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Diagnostics.Runtime;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Utils;
using ScubaDiver.Hooking;

namespace ScubaDiver
{
    /// <summary>Inspection commands for .NET targets</summary>
    public partial class DotNetDiver
    {
        /// <summary>Error of a property that wasn't read because its getter would have to run</summary>
        public const string GetterNotRun = "getter-not-run";
        private const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
                                              BindingFlags.Static | BindingFlags.DeclaredOnly;

        private readonly HandleTable _handles = new();

        protected override string InspectionRuntimeName => "managed";

        #region Finding and holding objects

        protected override FindObjectsResponse FindObjects(FindObjectsRequest request)
        {
            Predicate<string> matches = Filter.CreatePredicate(ToClrMdName(request.TypeFilter));
            // An object can move between the snapshot and the moment we take a reference to it. Then start over.
            const int tries = 5;
            for (int i = 1; ; i++)
            {
                RefreshRuntime();
                try
                {
                    lock (_clrMdLock)
                        return FindInSnapshot(request, matches);
                }
                catch (ArgumentException) when (i < tries)
                {
                    // Compact the heap now, so it's less likely to happen during the next try
                    GC.Collect();
                }
            }
        }

        private FindObjectsResponse FindInSnapshot(FindObjectsRequest request, Predicate<string> matches)
        {
            FindObjectsResponse response = new();
            Dictionary<ulong, bool> matchByType = new();
            List<object> found = new();
            foreach (ClrObject candidate in _runtime.Heap.EnumerateObjects())
            {
                ClrType type = candidate.Type;
                if (candidate.IsFree || type?.Name == null)
                    continue;
                if (!matchByType.TryGetValue(type.MethodTable, out bool isMatch))
                {
                    isMatch = matches(type.Name);
                    for (ClrType parent = type.BaseType; request.IncludeDerived && !isMatch && parent != null; parent = parent.BaseType)
                        isMatch = parent.Name != null && matches(parent.Name);
                    matchByType[type.MethodTable] = isMatch;
                }
                if (!isMatch)
                    continue;

                response.Total++;
                response.CountsByType.TryGetValue(type.Name, out int count);
                response.CountsByType[type.Name] = count + 1;
                if (found.Count < request.Limit)
                    found.Add(_converter.ConvertFromIntPtr(candidate.Address, type.MethodTable));
            }

            foreach (object o in found)
            {
                if (request.Hold)
                    _handles.Hold(request.Session, o);
                response.Items.Add(Describe(o));
            }
            return response;
        }

        /// <summary>Reflection writes "List`1[[...]]" where ClrMD writes "List&lt;...&gt;"</summary>
        private static string ToClrMdName(string filter)
        {
            int tick = filter?.IndexOf('`') ?? -1;
            return tick < 0 ? filter : filter.Substring(0, tick) + "<*>";
        }

        protected override object Hold(ObjectsRequest request)
        {
            List<ValueInfo> results = new();
            foreach (ValueInfo info in request.Objects)
            {
                object o = ToObject(info, null);
                _handles.Hold(request.Session, o);
                results.Add(Describe(o));
            }
            return results;
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ValueInfo info in request.Objects)
                _handles.Release(request.Session, info.Handle);
        }

        protected override void ReleaseAll(string session) => _handles.ReleaseAll(session);

        /// <summary>Fixes objects in place, so their memory can be looked at. They stay pinned until /unpin</summary>
        protected override object PinObjects(ObjectsRequest request)
        {
            List<ValueInfo> results = new();
            foreach (ValueInfo info in request.Objects)
            {
                object o = ToObject(info, null);
                ValueInfo pinned = Describe(o);
                pinned.Address = _freezer.Pin(o);
                results.Add(pinned);
            }
            return results;
        }

        #endregion

        #region Values

        protected override ValueInfo Describe(object value)
        {
            if (value == null)
                return new ValueInfo { Kind = ValueInfo.Null };
            Type type = value.GetType();
            if (type.IsPrimitiveEtc())
                return DescribePrimitive(value);
            if (type.IsEnum)
                return new ValueInfo { Kind = ValueInfo.Primitive, Type = type.FullName, Assembly = type.Assembly.GetName().Name, Encoded = value.ToString() };
            if (type == typeof(HarmonyWrapper.DummyParameterReplacement))
                return new ValueInfo { Kind = "unreadable", Type = "ref struct" };

            ValueInfo info = new()
            {
                Kind = ValueInfo.Object,
                Type = type.FullName,
                Assembly = type.Assembly.GetName().Name,
                Handle = _handles.HandleOf(value)
            };
            // Only types of the runtime itself, whose code is known to be safe to call
            if (value is Array array)
                info.Count = array.Length;
            else if (value is ICollection collection && type.Namespace?.StartsWith("System.Collections") == true)
                info.Count = collection.Count;
            else if (value is Guid || value is TimeSpan || value is DateTimeOffset || value is Version)
                info.Encoded = value.ToString();
            else if (value is StringBuilder builder)
                info.Encoded = builder.ToString(0, Math.Min(builder.Length, 1000));
            return info;
        }

        /// <param name="wanted">The type the value will be used as. Null if it doesn't matter</param>
        private object ToObject(ValueInfo info, Type wanted)
        {
            if (info == null || info.Kind == ValueInfo.Null)
            {
                if (wanted is { IsValueType: true } && Nullable.GetUnderlyingType(wanted) == null)
                    throw new InvalidCastException($"null can't be used as {wanted.FullName}");
                return null;
            }

            object value;
            switch (info.Kind)
            {
                case ValueInfo.Object when info.Handle != 0:
                    value = _handles.Get(info.Handle);
                    break;
                case ValueInfo.Object:
                    if (!_freezer.TryGetPinnedObject(info.Address, out value))
                        throw new InvalidOperationException($"No pinned object at 0x{info.Address:X}");
                    break;
                case ValueInfo.TypeRef:
                    value = Resolve(info);
                    break;
                case ValueInfo.Primitive:
                    Type exact = wanted == null ? null : Nullable.GetUnderlyingType(wanted) ?? wanted;
                    value = ParsePrimitive(info, exact);
                    break;
                default:
                    throw new ArgumentException($"A value of kind '{info.Kind}' can't be sent");
            }

            if (wanted != null && !wanted.IsInstanceOfType(value))
                throw new InvalidCastException($"{value.GetType().FullName} can't be used as {wanted.FullName}");
            return value;
        }

        private object ParsePrimitive(ValueInfo info, Type wanted)
        {
            if (wanted is { IsEnum: true })
                return Enum.Parse(wanted, info.Encoded.Trim('"'), ignoreCase: true);

            Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType(info.Type)).FirstOrDefault(t => t != null)
                        ?? Resolve(info);
            if (type.IsEnum)
                return Enum.Parse(type, info.Encoded, ignoreCase: true);

            object value = PrimitivesEncoder.Decode(info.Encoded, type);
            if (wanted == null || wanted.IsInstanceOfType(value))
                return value;
            if (wanted == typeof(IntPtr))
                return new IntPtr(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            if (wanted == typeof(UIntPtr))
                return new UIntPtr(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            // Not silently rounding: 1.5 must not become 2
            if (value is double or float or decimal && IsWholeNumber(wanted) &&
                Convert.ToDecimal(value, CultureInfo.InvariantCulture) % 1 != 0)
                throw new InvalidCastException($"{info.Encoded} is not a whole number");
            return Convert.ChangeType(value, wanted, CultureInfo.InvariantCulture);
        }

        private static bool IsWholeNumber(Type type) => Type.GetTypeCode(type) is >= TypeCode.SByte and <= TypeCode.UInt64;

        private Type Resolve(ValueInfo info)
        {
            lock (_clrMdLock)
                return _unifiedAppDomain.ResolveType(info.Type, info.Assembly);
        }

        /// <returns>The object to work on (null for static members) and its type</returns>
        private (object Instance, Type Type) ToTarget(ValueInfo info)
        {
            if (info.Kind == ValueInfo.TypeRef)
                return (null, Resolve(info));
            object instance = ToObject(info, null) ?? throw new NullReferenceException("The target object is null");
            return (instance, instance.GetType());
        }

        #endregion

        #region Members

        private sealed class Member
        {
            public string Name;
            public FieldInfo Field;
            public PropertyInfo Property;
            public Type Type => Field?.FieldType ?? Property.PropertyType;
            public bool IsStatic => Field?.IsStatic ?? (Property.GetMethod ?? Property.SetMethod).IsStatic;
        }

        /// <summary>
        /// Fields and properties, most derived first. An auto-property is one member that has both: it can be read
        /// from its field, without running code.
        /// </summary>
        private static IEnumerable<Member> MembersOf(Type type)
        {
            HashSet<string> seen = new();
            for (Type level = type; level != null; level = level.BaseType)
            {
                Dictionary<string, FieldInfo> fields = new();
                foreach (FieldInfo field in level.GetFields(Declared))
                    fields[field.Name] = field;
                foreach (PropertyInfo property in level.GetProperties(Declared))
                {
                    if (property.GetIndexParameters().Length > 0)
                        continue;
                    string backing = $"<{property.Name}>k__BackingField";
                    fields.TryGetValue(backing, out FieldInfo field);
                    fields.Remove(backing);
                    if (seen.Add(property.Name))
                        yield return new Member { Name = property.Name, Property = property, Field = field };
                }
                foreach (FieldInfo field in fields.Values)
                {
                    if (seen.Add(field.Name))
                        yield return new Member { Name = field.Name, Field = field };
                }
            }
        }

        private static Member FindMember(Type type, string name) =>
            MembersOf(type).FirstOrDefault(m => m.Name == name)
            ?? throw new MissingMemberException($"{type.FullName} has no field or property named '{name}'");

        private static object ReadMember(Member member, object instance, bool runGetters)
        {
            if (member.Field != null)
                return member.Field.GetValue(member.Field.IsStatic ? null : instance);
            if (member.Property.GetMethod == null)
                throw new InvalidOperationException("This property can only be written");
            if (!runGetters)
                throw new InvalidOperationException(GetterNotRun);
            return member.Property.GetValue(instance, null);
        }

        protected override ReadMembersResponse ReadMembers(ReadMembersRequest request)
        {
            ReadMembersResponse response = new();
            foreach (ValueInfo targetInfo in request.Targets)
            {
                ObjectMembers result = new();
                response.Results.Add(result);
                try
                {
                    (object instance, Type type) = ToTarget(targetInfo);
                    if (request.Members is { Count: > 0 })
                    {
                        foreach (string path in request.Members)
                            result.Members.Add(ReadOne(path, instance, type, request.RunGetters));
                    }
                    else
                    {
                        foreach (Member member in MembersOf(type).Where(m => m.IsStatic == (instance == null)))
                            result.Members.Add(ToMemberValue(member, () => ReadMember(member, instance, request.RunGetters)));
                    }
                }
                catch (Exception ex)
                {
                    result.Error = Explain(ex);
                }
            }
            return response;
        }

        private MemberValue ReadOne(string path, object instance, Type type, bool runGetters)
        {
            try
            {
                string[] parts = path.Split('.');
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    instance = ReadMember(FindMember(type, parts[i]), instance, runGetters);
                    if (instance == null)
                        return new MemberValue { Name = path, Source = "field", Value = Describe(null) };
                    type = instance.GetType();
                }
                Member member = FindMember(type, parts[parts.Length - 1]);
                MemberValue value = ToMemberValue(member, () => ReadMember(member, instance, runGetters));
                value.Name = path;
                return value;
            }
            catch (Exception ex)
            {
                return new MemberValue { Name = path, Error = Explain(ex) };
            }
        }

        private MemberValue ToMemberValue(Member member, Func<object> read)
        {
            MemberValue result = new()
            {
                Name = member.Name,
                DeclaredType = member.Type.FullName ?? member.Type.Name,
                Source = member.Field != null ? "field" : "property",
                CanWrite = member.Property?.SetMethod != null || (member.Field != null && !member.Field.IsInitOnly && !member.Field.IsLiteral)
            };
            try
            {
                result.Value = Describe(read());
            }
            catch (Exception ex)
            {
                result.Error = Explain(ex);
            }
            return result;
        }

        protected override MemberValue WriteMember(WriteMemberRequest request)
        {
            (object instance, Type type) = ToTarget(request.Target);
            Member member = FindMember(type, request.Member);
            object value = ToObject(request.Value, member.Type);
            if (member.Property?.SetMethod != null)
                member.Property.SetValue(instance, value, null);
            else if (member.Field != null)
                member.Field.SetValue(instance, value);
            else
                throw new InvalidOperationException($"{request.Member} can't be written");
            return ToMemberValue(member, () => ReadMember(member, instance, true));
        }

        protected override ReadItemsResponse ReadItems(ReadItemsRequest request)
        {
            object target = ToObject(request.Target, null);
            if (target is not IEnumerable items)
                throw new InvalidOperationException($"{target?.GetType().FullName ?? "null"} is not a collection");

            ReadItemsResponse response = new()
            {
                Total = (target as ICollection)?.Count
                        ?? target.GetType().GetProperty("Count", typeof(int))?.GetValue(target, null) as int?
            };
            int skipped = 0;
            IEnumerator enumerator = items.GetEnumerator();
            try
            {
                while (enumerator.MoveNext())
                {
                    if (skipped < request.Offset)
                    {
                        skipped++;
                        continue;
                    }
                    if (response.Items.Count == request.Count)
                    {
                        response.HasMore = true;
                        break;
                    }
                    object item = enumerator.Current;
                    ValueInfo info = Describe(item);
                    if (request.Hold && info.Handle != 0)
                        _handles.Hold(request.Session, item);
                    response.Items.Add(info);
                }
            }
            finally
            {
                (enumerator as IDisposable)?.Dispose();
            }
            return response;
        }

        private static string Explain(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null)
                ex = ex.InnerException;
            return ex.Message == GetterNotRun ? GetterNotRun : $"{ex.GetType().Name}: {ex.Message}";
        }

        #endregion
    }
}

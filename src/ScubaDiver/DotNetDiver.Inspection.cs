using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Microsoft.Diagnostics.Runtime;
using ScubaDiver.API;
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
            List<object> found = new();
            foreach (ClrObject candidate in MatchingObjects(matches, request.IncludeDerived))
            {
                response.Total++;
                if (found.Count < request.Limit)
                    found.Add(_converter.ConvertFromIntPtr(candidate.Address, candidate.Type.MethodTable));
            }
            response.Items = found.Select(o => Hold(request.Session, o, DescribeObject(o))).ToList();
            return response;
        }

        /// <summary>The objects of the current snapshot whose type matches</summary>
        private IEnumerable<ClrObject> MatchingObjects(Predicate<string> matches, bool includeDerived)
        {
            Dictionary<ulong, bool> matchByType = new();
            foreach (ClrObject candidate in _runtime.Heap.EnumerateObjects())
            {
                ClrType type = candidate.Type;
                if (candidate.IsFree || type?.Name == null)
                    continue;
                if (!matchByType.TryGetValue(type.MethodTable, out bool isMatch))
                {
                    isMatch = matches(type.Name);
                    for (ClrType parent = type.BaseType; includeDerived && !isMatch && parent != null; parent = parent.BaseType)
                        isMatch = parent.Name != null && matches(parent.Name);
                    matchByType[type.MethodTable] = isMatch;
                }
                if (isMatch)
                    yield return candidate;
            }
        }

        private ObjectOrRemoteAddress DescribeAndHold(string session, object o) => Hold(session, o, Describe(o));

        private ObjectOrRemoteAddress Hold(string session, object o, ObjectOrRemoteAddress described)
        {
            if (described.Handle != 0)
            {
                _handles.Hold(session, o);
                described.IsHeld = true;
            }
            return described;
        }

        /// <summary>Reflection writes "List`1[[...]]" where ClrMD writes "List&lt;...&gt;"</summary>
        private static string ToClrMdName(string filter)
        {
            int tick = filter?.IndexOf('`') ?? -1;
            return tick < 0 ? filter : filter.Substring(0, tick) + "<*>";
        }

        protected override void Release(ObjectsRequest request)
        {
            foreach (ObjectOrRemoteAddress info in request.Objects)
                _handles.Release(request.Session, info.Handle);
        }

        protected override void ReleaseAll(string session) => _handles.ReleaseAll(session);

        #endregion

        #region Values

        private ObjectOrRemoteAddress Describe(object value)
        {
            if (value == null)
                return ObjectOrRemoteAddress.Null;
            Type type = value.GetType();
            if (type.IsPrimitiveEtc())
                return DescribePrimitive(value);
            if (type.IsEnum)
                return new ObjectOrRemoteAddress { Type = type.FullName, Assembly = type.Assembly.GetName().Name, EncodedObject = value.ToString() };
            return DescribeObject(value);
        }

        /// <summary>Describes a value as an object, even when it's a string or a boxed number</summary>
        private ObjectOrRemoteAddress DescribeObject(object value)
        {
            Type type = value.GetType();
            ObjectOrRemoteAddress info = new()
            {
                IsRemoteAddress = true,
                Type = type.FullName,
                Assembly = type.Assembly.GetName().Name,
                Handle = _handles.HandleOf(value)
            };
            // Only types of the runtime itself, whose code is known to be safe to call
            if (value is Array array)
                info.Count = array.Length;
            else if (value is ICollection collection && type.Namespace?.StartsWith("System.Collections") == true)
                info.Count = collection.Count;
            else if (value is string text)
                info.EncodedObject = text.Substring(0, Math.Min(text.Length, 1000));
            else if (value is Guid || value is TimeSpan || value is DateTimeOffset || value is Version)
                info.EncodedObject = value.ToString();
            else if (value is StringBuilder builder)
                info.EncodedObject = builder.ToString(0, Math.Min(builder.Length, 1000));
            return info;
        }

        private object ToObject(ObjectOrRemoteAddress info)
        {
            if (info == null || info.IsNull)
                return null;
            if (info.Handle != 0)
                return _handles.Get(info.Handle);
            if (!_freezer.TryGetPinnedObject(info.RemoteAddress, out object value))
                throw new InvalidOperationException($"No pinned object at 0x{info.RemoteAddress:X}");
            return value;
        }

        private Type Resolve(ObjectOrRemoteAddress info)
        {
            lock (_clrMdLock)
                return _unifiedAppDomain.ResolveType(info.Type, info.Assembly);
        }

        /// <returns>The object to work on (null for static members) and its type</returns>
        private (object Instance, Type Type) ToTarget(ObjectOrRemoteAddress info)
        {
            if (info.IsType)
                return (null, Resolve(info));
            object instance = ToObject(info) ?? throw new NullReferenceException("The target object is null");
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
            foreach (ObjectOrRemoteAddress targetInfo in request.Targets)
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

        protected override ReadItemsResponse ReadItems(ReadItemsRequest request)
        {
            object target = ToObject(request.Target);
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
                    response.Items.Add(DescribeAndHold(request.Session, enumerator.Current));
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

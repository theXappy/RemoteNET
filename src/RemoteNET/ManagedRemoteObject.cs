using System;
using System.Collections.Generic;
using System.Reflection;
using RemoteNET.Common;
using RemoteNET.Internal;
using ScubaDiver.API;
using ScubaDiver.API.Hooking;
using ScubaDiver.API.Interactions;
using ScubaDiver.API.Interactions.Dumps;

namespace RemoteNET
{
    public class ManagedRemoteObject : RemoteObject
    {
        private static int NextIndex = 1;
        public int Index;

        private readonly RemoteApp _app;
        private RemoteObjectRef _ref;
        /// <summary>Set for objects that came from a request about many: they are only pinned and dumped when needed</summary>
        private readonly ObjectOrRemoteAddress _found;
        private bool _isHeld;
        private ManagedRemoteObject _pinned;
        private Type _type = null;

        private readonly Dictionary<Delegate, DiverCommunicator.LocalEventCallback> _eventCallbacksAndProxies;

        private RemoteObjectRef Ref => _ref ?? (_pinned ??= ((ManagedRemoteApp)_app).Pin(_found))._ref;

        public override ulong RemoteToken => Ref.Token;
        public override string TypeFullName => _found?.Type ?? _ref.GetTypeDump().FullTypeName;
        public override ObjectOrRemoteAddress ToOora() => _found ?? new ObjectOrRemoteAddress
        {
            IsRemoteAddress = true,
            RemoteAddress = _ref.Token,
            Type = TypeFullName,
            Handle = _ref.RemoteObjectInfo.Handle
        };

        internal ManagedRemoteObject(RemoteObjectRef reference, RemoteApp remoteApp)
        {
            Index = NextIndex++;
            _app = remoteApp;
            _ref = reference;
            _eventCallbacksAndProxies = new Dictionary<Delegate, DiverCommunicator.LocalEventCallback>();
        }

        internal ManagedRemoteObject(ObjectOrRemoteAddress found, RemoteApp remoteApp) : this((RemoteObjectRef)null, remoteApp)
        {
            _found = found;
            // Ours to release now. Another proxy of the same result must not do it again
            (_isHeld, found.IsHeld) = (found.IsHeld, false);
        }

        /// <summary>
        /// Gets the type of the proxied remote object, in the remote app. (This does not reutrn `typeof(RemoteObject)`)
        /// </summary>
        public new Type GetType() => GetRemoteType();
        public override Type GetRemoteType()
        {
            return _type ??= _app.GetRemoteType(Ref.GetTypeDump());
        }

        public ObjectOrRemoteAddress SetField(string fieldName, ObjectOrRemoteAddress newValue)
        {
            InvocationResults invokeRes = Ref.SetField(fieldName, newValue);
            return invokeRes.ReturnedObjectOrAddress;

        }
        public (bool hasResults, ObjectOrRemoteAddress returnedValue) InvokeMethod(string methodName,
            params ObjectOrRemoteAddress[] args)
            => InvokeMethod(methodName, args);

        public (bool hasResults, ObjectOrRemoteAddress returnedValue) InvokeMethod(string methodName,
            string[] genericArgsFullTypeNames,
            params ObjectOrRemoteAddress[] args)
        {
            InvocationResults invokeRes = Ref.InvokeMethod(methodName, genericArgsFullTypeNames, args);
            if (invokeRes.VoidReturnType)
            {
                return (false, null);
            }
            return (true, invokeRes.ReturnedObjectOrAddress);
        }

        public override dynamic Dynamify()
        {
            // Adding fields 
            TypeDump typeDump = Ref.GetTypeDump();

            var factory = new DynamicRemoteObjectFactory();
            return factory.Create(_app, this, typeDump);
        }


        public override void Release()
        {
            if (!_isHeld)
                return;
            _isHeld = false;
            _app.Communicator?.ReleaseLater(_found);
        }

        ~ManagedRemoteObject()
        {
            Release();
            try
            {
                _ref?.RemoteRelease();
            }
            catch
            {
                // Remote process might be gone; never let finalizer exceptions crash the host.
            }
            _ref = null;
        }

        public override string ToString()
        {
            return $"{nameof(ManagedRemoteObject)}. Type: {TypeFullName} Reference: [{(object)_ref ?? _found}]";
        }

        public ObjectOrRemoteAddress GetField(string name)
        {
            var res = Ref.GetField(name);
            return res.ReturnedObjectOrAddress;
        }
        public void EventSubscribe(string eventName, Delegate callback)
        {
            // TODO: Add a check for amount of parameters and types (need to be dynamics)
            // See implementation inside DynamicEventProxy

            DiverCommunicator.LocalEventCallback callbackProxy = (ObjectOrRemoteAddress[] args, ObjectOrRemoteAddress retVal) =>
            {
                DynamicRemoteObject[] droParameters = new DynamicRemoteObject[args.Length];
                for (int i = 0; i < args.Length; i++)
                {
                    RemoteObject ro = _app.GetRemoteObject(args[i]);
                    DynamicRemoteObject dro = ro.Dynamify() as DynamicRemoteObject;

                    droParameters[i] = dro;
                }
                DynamicRemoteObject droRetValue = _app.GetRemoteObject(retVal).Dynamify() as DynamicRemoteObject;

                // Call the callback with the proxied parameters (using DynamicRemoteObjects)
                callback.DynamicInvoke(droParameters, droRetValue);

                // TODO: Change this so the callback can actually return stuff?
                return (true, null);
            };

            _eventCallbacksAndProxies[callback] = callbackProxy;

            Ref.EventSubscribe(eventName, callbackProxy);
        }
        public void EventUnsubscribe(string eventName, Delegate callback)
        {
            if (_eventCallbacksAndProxies.TryGetValue(callback, out DiverCommunicator.LocalEventCallback callbackProxy))
            {
                Ref.EventUnsubscribe(eventName, callbackProxy);

                _eventCallbacksAndProxies.Remove(callback);
            }
        }

        public override ObjectOrRemoteAddress GetItem(ObjectOrRemoteAddress key)
        {
            return  Ref.GetItem(key);
        }

        public override RemoteObject Cast(Type t)
        {
            throw new NotImplementedException("Not implemented in Managed context");
        }

        /// <summary>
        /// Hooks a method on this specific instance.
        /// This is a convenience method that calls app.HookingManager.HookMethod with this instance.
        /// </summary>
        /// <param name="methodToHook">The method to hook</param>
        /// <param name="pos">Position of the hook (Prefix, Postfix, or Finalizer)</param>
        /// <param name="hookAction">The callback to invoke when the method is called</param>
        /// <returns>True on success</returns>
        public override bool Hook(MethodBase methodToHook, HarmonyPatchPosition pos, DynamifiedHookCallback hookAction)
        {
            return _app.HookingManager.HookMethod(methodToHook, pos, hookAction, this);
        }
    }
}

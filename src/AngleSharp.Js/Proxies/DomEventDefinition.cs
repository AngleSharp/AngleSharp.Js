namespace AngleSharp.Js
{
    using AngleSharp.Dom;
    using Jint;
    using Jint.Native;
    using Jint.Native.Function;
    using System;
    using System.Reflection;

    /// <summary>
    /// One event-handler member of a DOM type - "onclick" and its kin - as the accessor pair
    /// a prototype declares for it.
    /// </summary>
    /// <remarks>
    /// The pair is process-shared along with the rest of the type's members, so this object
    /// must stay free of anything belonging to an engine: it holds the two reflected accessors
    /// and derives everything else from the receiver. It doubles as the key a node files its
    /// handler under, which is what keeps the handler itself - the one thing here that is per
    /// node and per engine - on the node.
    /// </remarks>
    sealed class DomEventDefinition
    {
        private readonly MethodInfo _addHandler;
        private readonly MethodInfo _removeHandler;
        private readonly Action<Object, DomEventHandler> _add;
        private readonly Action<Object, DomEventHandler> _remove;

        public DomEventDefinition(MethodInfo addHandler, MethodInfo removeHandler)
        {
            _addHandler = addHandler;
            _removeHandler = removeHandler;
        }

        //  for a registered event handler, see DomRegistration
        public DomEventDefinition(Action<Object, DomEventHandler> add, Action<Object, DomEventHandler> remove)
        {
            _add = add;
            _remove = remove;
        }

        public Boolean IsSameAs(DomEventDefinition other) =>
            _addHandler == other._addHandler && _removeHandler == other._removeHandler &&
            _add == other._add && _remove == other._remove;

        public JsValue GetHandler(JsValue thisObject, JsValue[] arguments)
        {
            var node = GetNode(thisObject);
            var registration = node?.GetEventHandler(this);
            return registration?.Function ?? JsValue.Null;
        }

        public JsValue SetHandler(JsValue thisObject, JsValue[] arguments)
        {
            var node = GetNode(thisObject);
            var value = arguments.Length > 0 ? arguments[0] : JsValue.Undefined;

            if (node != null)
            {
                var previous = node.RemoveEventHandler(this);

                if (previous != null)
                {
                    if (_remove != null)
                    {
                        _remove.Invoke(node.Value, previous.Handler);
                    }
                    else
                    {
                        _removeHandler?.Invoke(node.Value, new Object[] { previous.Handler });
                    }
                }

                var engine = node.Instance;

                if (value.AsFunction(engine) is Function function)
                {

                    var handler = function.ToEventHandler(engine);

                    node.SetEventHandler(this, new Registration(value, handler));

                    if (_add != null)
                    {
                        _add.Invoke(node.Value, handler);
                    }
                    else
                    {
                        _addHandler?.Invoke(node.Value, new Object[] { handler });
                    }
                }
            }

            return value;
        }

        //  The handlers of the window are globals, too (onload = ..., or onmessage = ... in a
        //  worker), whose accessors are called with the global object, which stands for the window.
        private static DomNodeInstance GetNode(JsValue thisObject)
        {
            if (thisObject.As<DomNodeInstance>() is DomNodeInstance node)
            {
                return node;
            }

            var instance = thisObject.GetEngineInstance();
            return instance != null && ReferenceEquals(thisObject, instance.Jint.Global) ? instance.Window : null;
        }

        /// <summary>
        /// The handler currently assigned to a single node for a single event.
        /// </summary>
        public sealed class Registration
        {
            public Registration(JsValue function, DomEventHandler handler)
            {
                Function = function;
                Handler = handler;
            }

            /// <summary>
            /// The function that was assigned, as it has to be handed back on read.
            /// </summary>
            public JsValue Function { get; }

            /// <summary>
            /// The listener that was subscribed, as it has to be handed back on removal.
            /// </summary>
            public DomEventHandler Handler { get; }
        }
    }
}

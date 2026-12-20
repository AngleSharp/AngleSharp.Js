namespace AngleSharp.Js.Dom
{
    using AngleSharp.Attributes;
    using AngleSharp.Browser;
    using AngleSharp.Dom;
    using AngleSharp.Dom.Events;
    using AngleSharp.Io;
    using AngleSharp.Js;
    using AngleSharp.Text;
    using AngleSharp.Scripting;
    using Jint.Native;
    using System;
    using System.Collections.Generic;
    using System.IO;

    /// <summary>
    /// Represents a dedicated worker as seen from a window.
    /// </summary>
    [DomName("Worker")]
    [DomExposed("Window")]
    public sealed class Worker : EventTarget
    {
        #region Fields

        private const String MessageEventName = "message";

        private readonly IWindow _window;
        private readonly IBrowsingContext _workerContext;
        private readonly JsScriptingService _scripting;
        private readonly IEventLoop _workerLoop;
        private readonly Queue<SerializedMessage> _pendingMessages;

        private IDocument _workerDocument;
        private Boolean _initialized;
        private Exception _startupError;
        private Boolean _terminated;

        #endregion

        #region ctor

        /// <summary>
        /// Creates a new worker and starts the worker script in a separate context.
        /// </summary>
        public Worker(IWindow window, String source)
            : this(window, source, null)
        {
        }

        /// <summary>
        /// Creates a new worker and starts the worker script in a separate context. If that fails
        /// it is told by an error event, as it happens later.
        /// </summary>
        /// <param name="window">The window creating the worker.</param>
        /// <param name="source">The address of the script.</param>
        /// <param name="options">The options, e.g. that the script is a module.</param>
        [DomConstructor]
        public Worker(IWindow window, String source, WorkerOptions options)
        {
            if (window == null)
            {
                throw new ArgumentNullException(nameof(window));
            }

            if (String.IsNullOrEmpty(source))
            {
                throw new ArgumentException("The worker source URL cannot be empty.", nameof(source));
            }

            var isModule = options?.Type == "module";

            if (!isModule && options?.Type != null && options.Type != "classic")
            {
                throw new ArgumentException($"The type '{options.Type}' is not known.", nameof(options));
            }

            _window = window;

            var ownerDocument = _window.Document;
            var parentContext = ownerDocument.Context;
            _scripting = parentContext.GetService<JsScriptingService>() ?? throw new DomException(DomError.NotSupported);
            EnsureLoaderAvailable();
            var workerUrl = ResolveUrl(source);
            _pendingMessages = new Queue<SerializedMessage>();

            // Check the parent's capabilities before starting a thread that a failed constructor
            // would leave unreachable. Release it if context creation or scheduling fails too.
            _workerLoop = new JsEventLoop();
            try
            {
                _workerContext = CreateContext(parentContext, _scripting, _workerLoop);

                Enqueue(_workerLoop, TaskPriority.Critical, () =>
                {
                    try
                    {
                        InitializeWorker(workerUrl, isModule);
                    }
                    catch (Exception ex)
                    {
                        _startupError = ex;
                        MessageTaskQueue.Enqueue(ownerDocument, () => ReportStartupError(workerUrl, ex));
                    }
                });
            }
            catch
            {
                try
                {
                    _workerContext?.Dispose();
                }
                finally
                {
                    ((IDisposable)_workerLoop).Dispose();
                }

                throw;
            }
        }

        #endregion

        #region Properties

        internal Exception StartupError => _startupError;

        /// <summary>
        /// Raised when the script of the worker could not be started.
        /// </summary>
        [DomName("onerror")]
        public event DomEventHandler Failed
        {
            add { AddEventListener(EventNames.Error, value); }
            remove { RemoveEventListener(EventNames.Error, value); }
        }

        internal Boolean IsInitialized => _initialized;

        internal Object EvaluateInWorker(String source)
        {
            if (_workerDocument == null)
            {
                return null;
            }

            return _scripting.EvaluateScript(_workerDocument, source, MimeTypeNames.DefaultJavaScript, _workerDocument.Url);
        }

        #endregion

        #region Events

        /// <summary>
        /// Adds or removes the handler for the message event.
        /// </summary>
        [DomName("onmessage")]
        public event DomEventHandler Message
        {
            add { AddEventListener(MessageEventName, value, false); }
            remove { RemoveEventListener(MessageEventName, value, false); }
        }

        /// <summary>
        /// Adds or removes the handler for a message that could not be deserialized.
        /// </summary>
        [DomName("onmessageerror")]
        public event DomEventHandler MessageError
        {
            add { AddEventListener("messageerror", value, false); }
            remove { RemoveEventListener("messageerror", value, false); }
        }

        #endregion

        #region Methods

        /// <summary>
        /// Posts a message to the running worker script.
        /// </summary>
        [DomName("postMessage")]
        public void PostMessage(JsValue message, Object transfer = null) => Post(message, transfer);

        /// <summary>
        /// Posts a message to the running worker script, for .NET: the message is a value of
        /// script or what a structured clone takes (e.g. a string or bytes).
        /// </summary>
        public void PostMessage(Object message, Object transfer = null) => Post(message, transfer);

        private void Post(Object message, Object transfer)
        {
            if (_terminated)
            {
                return;
            }

            //  it had its error event, and what is sent to it goes nowhere
            if (_startupError != null)
            {
                return;
            }

            var serialized = MessageTransfer.Clone(message, transfer, _initialized ? _workerDocument : null);

            if (!_initialized)
            {
                lock (_pendingMessages)
                {
                    _pendingMessages.Enqueue(serialized);
                }

                return;
            }

            Enqueue(_workerLoop, TaskPriority.Normal, () => DeliverToWorker(serialized));
        }

        /// <summary>
        /// Terminates the running worker.
        /// </summary>
        [DomName("terminate")]
        public void Terminate()
        {
            _terminated = true;

            if (_workerLoop is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        #endregion

        #region Helpers

        internal void PostMessageToOwner(Object message, Object transfer = null)
        {
            if (_terminated)
            {
                return;
            }

            var origin = _workerDocument?.Origin ?? String.Empty;
            var serialized = MessageTransfer.Clone(message, transfer, _window.Document);
            MessageTaskQueue.Enqueue(_window.Document, () => WindowExtensions.DeliverMessage(
                _window.Document,
                serialized,
                origin,
                null,
                ev => Dispatch(ev)));
        }

        private void ReportStartupError(Url source, Exception error)
        {
            if (!_terminated)
            {
                var ev = new ErrorEvent();
                ev.Init(source.Href, 0, 0, error);
                Dispatch(ev);
            }
        }

        private void InitializeWorker(Url sourceUrl, Boolean isModule)
        {
            _workerDocument = _workerContext.OpenAsync(request => request.Address(sourceUrl).Content("<!doctype html>")).GetAwaiter().GetResult();
            WindowExtensions.RegisterWorkerWindow(_workerDocument.DefaultView, this);
            var source = FetchWorkerScript(sourceUrl);
            _scripting.EvaluateScript(_workerDocument, WorkerBootstrap, MimeTypeNames.DefaultJavaScript, sourceUrl.Href);
            _scripting.EvaluateScript(_workerDocument, source, isModule ? "module" : MimeTypeNames.DefaultJavaScript, sourceUrl.Href);

            _initialized = true;

            lock (_pendingMessages)
            {
                while (_pendingMessages.Count > 0)
                {
                    DeliverToWorker(_pendingMessages.Dequeue());
                }
            }
        }

        //  A message event of the global of the worker, as for a window: onmessage (also when
        //  assigned as a global) and the listeners of message get it, or messageerror for what
        //  can't be deserialized.
        private void DeliverToWorker(SerializedMessage message)
        {
            var global = _workerDocument.DefaultView;
            WindowExtensions.DeliverMessage(_workerDocument, message, String.Empty, null, ev => global.Dispatch(ev));
        }

        private String FetchWorkerScript(Url source) => FetchScript(_window.Document, source);

        /// <summary>
        /// Creates the context of a worker, running scripts on its own loop and loading
        /// with the loaders of the context creating it. It has the services of that context,
        /// e.g. its console, requesters or the runtime of WebAssembly, which reflection also
        /// takes the DOM of the libraries from; a service given by a creator is created anew
        /// for the worker, as a browsing context does for its own.
        /// </summary>
        internal static IBrowsingContext CreateContext(IBrowsingContext parentContext, JsScriptingService scripting, IEventLoop loop)
        {
            var workerConfig = new Configuration(parentContext.OriginalServices)
                .Without<JsScriptingService>()
                .With(scripting)
                .WithOnly(loop)
                .WithOnly<IResourceLoader>(_ => parentContext.GetService<IResourceLoader>())
                .WithOnly<IDocumentLoader>(_ => parentContext.GetService<IDocumentLoader>());

            return BrowsingContext.New(workerConfig);
        }

        /// <summary>
        /// Fetches the script of a worker for the given document.
        /// </summary>
        internal static String FetchScript(IDocument owner, Url source)
        {
            var loader = owner.Context.GetService<IDocumentLoader>();

            if (loader == null)
            {
                throw new DomException(DomError.NotSupported);
            }

            var request = new DocumentRequest(source)
            {
                Referer = owner.DocumentUri,
            };

            using (var response = loader.FetchAsync(request).Task.GetAwaiter().GetResult())
            {
                if (response?.Content == null)
                {
                    throw new DomException(DomError.NotSupported);
                }

                using (var reader = new StreamReader(response.Content))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        private void EnsureLoaderAvailable()
        {
            var loader = _window.Document.Context.GetService<IDocumentLoader>();

            if (loader == null)
            {
                throw new DomException(DomError.NotSupported);
            }
        }

        private Url ResolveUrl(String source) => ResolveUrl(_window.Document, source);

        internal static Url ResolveUrl(IDocument document, String source)
        {
            if (source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                return Url.Create(source);
            }

            var documentUrl = document.Url;

            if (String.IsNullOrEmpty(documentUrl) || documentUrl.Is("about:blank"))
            {
                documentUrl = "https://example.com/";
            }

            return new Url(new Url(documentUrl), source);
        }

        internal static void Enqueue(IEventLoop loop, TaskPriority priority, Action action)
        {
            if (loop != null)
            {
                loop.Enqueue(() => action(), priority);
            }
            else
            {
                action();
            }
        }

        internal const String WorkerBootstrap = @"(function () {
if (typeof self === 'undefined') {
    this.self = this;
}
})();";

        #endregion

    }

    /// <summary>
    /// Represents the options of creating a worker.
    /// </summary>
    [DomName("WorkerOptions")]
    public sealed class WorkerOptions
    {
        /// <summary>
        /// Gets or sets the type of the script, i.e. classic (the default) or module.
        /// </summary>
        [DomName("type")]
        public String Type { get; set; }

        /// <summary>
        /// Gets or sets the name of the worker, for debugging.
        /// </summary>
        [DomName("name")]
        public String Name { get; set; }
    }
}

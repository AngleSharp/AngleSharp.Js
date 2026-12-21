namespace AngleSharp.Js.Tests
{
    using AngleSharp.Browser;
    using AngleSharp.Dom;
    using AngleSharp.Io;
    using AngleSharp.Js.Tests.Mocks;
    using AngleSharp.Scripting;
    using NUnit.Framework;
    using System;
    using System.Diagnostics;
    using System.Threading;
    using System.Threading.Tasks;

    [TestFixture]
    public class WorkerTests
    {
        private sealed class SourcesRequester : BaseRequester
        {
            private readonly System.Collections.Generic.Dictionary<String, String> _sources;

            public SourcesRequester(System.Collections.Generic.Dictionary<String, String> sources)
            {
                _sources = sources;
            }

            public override Boolean SupportsProtocol(String protocol) => true;

            protected override Task<AngleSharp.Io.IResponse> PerformRequestAsync(AngleSharp.Io.Request request, System.Threading.CancellationToken cancel)
            {
                var found = _sources.TryGetValue(request.Address.Href, out var source);
                return Task.FromResult<AngleSharp.Io.IResponse>(new AngleSharp.Io.DefaultResponse
                {
                    Address = request.Address,
                    StatusCode = found ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.NotFound,
                    Content = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(source ?? String.Empty)),
                });
            }
        }

        private static Task<AngleSharp.Dom.IDocument> OpenWithSourcesAsync(params (String Address, String Source)[] sources) =>
            OpenWithSourcesAsync(config => config, sources);

        private static async Task<AngleSharp.Dom.IDocument> OpenWithSourcesAsync(Func<IConfiguration, IConfiguration> configure, params (String Address, String Source)[] sources)
        {
            var map = new System.Collections.Generic.Dictionary<String, String>();

            foreach (var (address, source) in sources)
            {
                map[address] = source;
            }

            var config = configure(Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new SourcesRequester(map))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true }));
            return await BrowsingContext.New(config).OpenAsync(m => m.Address("https://example.com/").Content("<!doctype html>"));
        }

        private static async Task<Boolean> WaitFor(Func<Boolean> condition)
        {
            for (var i = 0; i < 300 && !condition(); i++)
            {
                await Task.Delay(10);
            }

            return condition();
        }

        [Test]
        public async Task WorkerRunsAModuleWithItsImports()
        {
            var document = await OpenWithSourcesAsync(
                ("https://example.com/worker.js", "import { v } from './dep.js'; self.__v = v + 1;"),
                ("https://example.com/dep.js", "export const v = 41;"));
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js", new AngleSharp.Js.Dom.WorkerOptions { Type = "module" });

            Assert.IsTrue(await WaitFor(() => worker.IsInitialized || worker.StartupError != null));
            Assert.IsNull(worker.StartupError, worker.StartupError?.ToString());
            Assert.AreEqual("42", worker.EvaluateInWorker("String(self.__v)")?.ToString());
            worker.Terminate();
        }

#if !NETFRAMEWORK
        //  crypto.subtle is not available on .NET Framework
        [Test]
        public async Task WorkerHasWebCrypto()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "crypto.subtle.digest('SHA-1', new Uint8Array(0)).then(function (d) { self.__d = d.byteLength; });"));
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");

            Assert.IsTrue(await WaitFor(() => worker.IsInitialized || worker.StartupError != null));
            Assert.IsNull(worker.StartupError, worker.StartupError?.ToString());
            Assert.IsTrue(await WaitFor(() => worker.EvaluateInWorker("String(self.__d)")?.ToString() == "20"));
            Assert.AreEqual("object,function", worker.EvaluateInWorker("[typeof crypto.subtle, typeof CryptoKey].join()")?.ToString());
            worker.Terminate();
        }
#endif

        [Test]
        public async Task WorkerKnowsItsAddress()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/a/worker.js", ""));
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/a/worker.js");

            Assert.IsTrue(await WaitFor(() => worker.IsInitialized || worker.StartupError != null));
            Assert.AreEqual("https://example.com/a/worker.js", worker.EvaluateInWorker("location.href")?.ToString());
            worker.Terminate();
        }

        [Test]
        public async Task ModuleSyntaxInAClassicWorkerGivesAnErrorEventAndPostingStaysQuiet()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "import 'https://example.com/dep.js';"));
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");
            var failed = false;
            worker.Failed += (_, _) => failed = true;

            Assert.IsTrue(await WaitFor(() => failed));
            Assert.IsNotNull(worker.StartupError);
            Assert.DoesNotThrow(() => worker.PostMessage("x"));
            worker.Terminate();
        }

        [Test]
        public async Task ScriptGetsAnErrorEventOfAWorkerAndCanPostToIt()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "not valid javascript ("));
            document.ExecuteScript(@"
                var w = new Worker('https://example.com/worker.js', { type: 'classic' });
                w.onerror = function (e) { document.title = 'error:' + e.type; };
                w.postMessage('sent right away');");

            Assert.IsTrue(await WaitFor(() => document.Title == "error:error"), document.Title);
        }

        [Test]
        public async Task SharedWorkerIsSharedByTheScriptsCreatingIt()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/shared.js",
                "var count = 0; onconnect = function (e) { var port = e.ports[0]; count++; port.onmessage = function (m) { port.postMessage(m.data + ':' + count); }; };"));
            document.ExecuteScript(@"
                window.log = [];
                var a = new SharedWorker('shared.js');
                a.port.onmessage = function (e) { log.push('a=' + e.data); };
                a.port.postMessage('ping');
                var b = new SharedWorker('shared.js');
                b.port.onmessage = function (e) { log.push('b=' + e.data); };
                b.port.postMessage('pong');");

            Assert.IsTrue(await WaitFor(() => document.ExecuteScript("log.length")?.ToString() == "2"));
            var log = document.ExecuteScript("log.sort().join(',')")?.ToString();
            Assert.AreEqual("a=ping:2,b=pong:2", log);
        }

        [Test]
        public async Task SharedWorkerStartsOnlyAfterTheTaskCreatingIt()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/shared.js",
                "var count = 0; onconnect = function (e) { var port = e.ports[0]; count++; port.onmessage = function (m) { port.postMessage(m.data + ':' + count); }; };"));
            //  ample time for a worker started right away to answer before the second connects
            document.ExecuteScript(@"
                window.log = [];
                var a = new SharedWorker('shared.js');
                a.port.onmessage = function (e) { log.push('a=' + e.data); };
                a.port.postMessage('ping');
                var until = Date.now() + 300;
                while (Date.now() < until) {}
                var b = new SharedWorker('shared.js');
                b.port.onmessage = function (e) { log.push('b=' + e.data); };
                b.port.postMessage('pong');");

            Assert.IsTrue(await WaitFor(() => document.ExecuteScript("log.length")?.ToString() == "2"));
            var log = document.ExecuteScript("log.sort().join(',')")?.ToString();
            Assert.AreEqual("a=ping:2,b=pong:2", log);
        }

        [Test]
        public async Task SharedWorkerFailingToStartIsAnErrorForEveryScriptCreatingIt()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/broken.js", "not valid javascript ("));
            document.ExecuteScript(@"
                window.log = [];
                new SharedWorker('broken.js').onerror = function (e) { log.push('a=' + e.type); };
                new SharedWorker('broken.js').onerror = function (e) { log.push('b=' + e.type); };");

            Assert.IsTrue(await WaitFor(() => document.ExecuteScript("log.length")?.ToString() == "2"));
            Assert.AreEqual("a=error,b=error", document.ExecuteScript("log.sort().join(',')")?.ToString());
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task WorkerErrorIsDispatchedAsAnEngineTask(Boolean shared)
        {
            var document = await OpenWithSourcesAsync(("https://example.com/broken.js", "not valid javascript (")).ConfigureAwait(false);
            var instance = document.Context.GetService<JsScriptingService>().GetOrCreateInstance(document);
            var dispatched = new TaskCompletionSource<Boolean>();
            var loopEntered = new TaskCompletionSource<Boolean>();
            var releaseLoop = new TaskCompletionSource<Boolean>();
            var loop = document.Context.GetService<IEventLoop>();
            loop.Enqueue(_ =>
            {
                loopEntered.TrySetResult(true);
                releaseLoop.Task.GetAwaiter().GetResult();
            }, TaskPriority.Normal);

            try
            {
                Assert.AreSame(loopEntered.Task, await Task.WhenAny(loopEntered.Task, Task.Delay(3000)).ConfigureAwait(false));

                if (shared)
                {
                    var worker = new AngleSharp.Js.Dom.SharedWorker(document.DefaultView, "broken.js");
                    worker.Failed += (_, _) => dispatched.TrySetResult(
                        EngineInstance.Current == instance && Monitor.IsEntered(instance.Jint));
                }
                else
                {
                    var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "broken.js");
                    worker.Failed += (_, _) => dispatched.TrySetResult(
                        EngineInstance.Current == instance && Monitor.IsEntered(instance.Jint));
                }
            }
            finally
            {
                releaseLoop.TrySetResult(true);
            }

            Assert.AreSame(dispatched.Task, await Task.WhenAny(dispatched.Task, Task.Delay(3000)).ConfigureAwait(false));
            Assert.IsTrue(await dispatched.Task.ConfigureAwait(false));
        }

        [Test]
        public async Task SharedWorkerOfAnotherNameIsAnother()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/shared.js",
                "var count = 0; onconnect = function (e) { count++; e.ports[0].postMessage(count); };"));
            document.ExecuteScript(@"
                window.log = [];
                new SharedWorker('shared.js', 'one').port.onmessage = function (e) { log.push(e.data); };
                new SharedWorker('shared.js', { name: 'two' }).port.onmessage = function (e) { log.push(e.data); };");

            Assert.IsTrue(await WaitFor(() => document.ExecuteScript("log.length")?.ToString() == "2"));
            Assert.AreEqual("1,1", document.ExecuteScript("log.join(',')")?.ToString());
        }

        [Test]
        public async Task SharedWorkerKeyIncludesResolvedScriptUrl()
        {
            var source = "var count = 0; onconnect = function (e) { count++; e.ports[0].postMessage(count); };";
            var document = await OpenWithSourcesAsync(
                ("https://example.com/shared.js", source),
                ("https://example.com/other.js", source)).ConfigureAwait(false);
            document.ExecuteScript(@"
                window.log = [];
                new SharedWorker('shared.js', 'same').port.onmessage = function (e) { log.push('a=' + e.data); };
                new SharedWorker('/shared.js', 'same').port.onmessage = function (e) { log.push('b=' + e.data); };
                new SharedWorker('other.js', 'same').port.onmessage = function (e) { log.push('c=' + e.data); };");

            Assert.IsTrue(await WaitFor(() => document.ExecuteScript("log.length")?.ToString() == "3").ConfigureAwait(false));
            Assert.AreEqual("a=1,b=2,c=1", document.ExecuteScript("log.sort().join(',')")?.ToString());
        }

        [Test]
        public async Task UnknownWorkerTypeIsRefused()
        {
            var document = await OpenWithSourcesAsync();

            Assert.Throws<ArgumentException>(() => new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/w.js", new AngleSharp.Js.Dom.WorkerOptions { Type = "other" }));
        }

        [Test]
        public async Task WorkerConstructorShouldExistOnWindow()
        {
            var result = await "typeof Worker".EvalScriptAsync().ConfigureAwait(false);
            Assert.AreEqual("function", result);
        }

        [Test]
        public async Task WorkerReceivesBytesAsArrayBuffer()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new DelayedRequester(0, "self.onmessage = function (event) { self.__kind = event.data instanceof ArrayBuffer ? new Uint8Array(event.data)[0] : 'other'; };"))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true });

            var context = BrowsingContext.New(config);
            var document = await context.OpenAsync(request => request.Content("<!doctype html><div></div>")).ConfigureAwait(false);
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");
            var retries = 200;

            while (retries-- > 0 && !worker.IsInitialized && worker.StartupError == null)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            worker.PostMessage(new Byte[] { 42 });
            retries = 200;

            while (retries-- > 0 && worker.EvaluateInWorker("String(self.__kind)")?.ToString() == "undefined")
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.AreEqual("42", worker.EvaluateInWorker("String(self.__kind)")?.ToString());
        }

        /// <summary>
        /// The message handler runs on the worker's loop, the evaluation on the calling thread.
        /// Both are the same engine, and Jint is not thread-safe, so a listener has to hold the
        /// engine just as a script does - unheld, the read lands in the middle of the writes.
        /// </summary>
        [Test]
        public async Task WorkerListenerAndEvaluationDoNotRunConcurrently()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new DelayedRequester(0, "self.onmessage = function () { for (var i = 0; i < 200000; i++) { self.__n = i; } self.__done = true; };"))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true });

            var context = BrowsingContext.New(config);
            var document = await context.OpenAsync(request => request.Content("<!doctype html><div></div>")).ConfigureAwait(false);
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");
            var retries = 200;

            while (retries-- > 0 && !worker.IsInitialized && worker.StartupError == null)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            worker.PostMessage("go");
            var deadline = DateTime.UtcNow.AddSeconds(20);

            while (DateTime.UtcNow < deadline && worker.EvaluateInWorker("String(self.__done)")?.ToString() != "true")
            {
                //  Between two reads of the counter the handler cannot have moved on.
                Assert.AreEqual("true", worker.EvaluateInWorker("var a = self.__n, b = self.__n; String(a === b)")?.ToString());
            }

            Assert.AreEqual("199999", worker.EvaluateInWorker("String(self.__n)")?.ToString());
        }

        [Test]
        public async Task WorkerCanBeConstructedFromClr()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new DelayedRequester(0, "self.__ran = 1; self.onmessage = function (event) { self.postMessage(event.data); };"))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true });

            var context = BrowsingContext.New(config);
            var document = await context.OpenAsync(request => request.Content("<!doctype html><div></div>")).ConfigureAwait(false);
            var worker = default(AngleSharp.Js.Dom.Worker);
            Assert.DoesNotThrow(() => worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js"));

            var retries = 200;

            while (retries-- > 0 && !worker.IsInitialized && worker.StartupError == null)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.IsNull(worker.StartupError);
            Assert.IsTrue(worker.IsInitialized);
            Assert.AreEqual("1", worker.EvaluateInWorker("String(self.__ran)")?.ToString());
            Assert.AreEqual("object", worker.EvaluateInWorker("typeof self")?.ToString());
            Assert.AreEqual("function", worker.EvaluateInWorker("typeof self.postMessage")?.ToString());
            Assert.AreEqual("function", worker.EvaluateInWorker("typeof self.onmessage")?.ToString());

            String fromWorker = null;
            worker.AddEventListener("message", (sender, ev) => fromWorker = (ev as AngleSharp.Dom.Events.MessageEvent)?.Data?.ToString(), false);
            var callResult = worker.EvaluateInWorker("try { self.postMessage('ping'); 'ok'; } catch (e) { 'err:' + e; }")?.ToString();
            Assert.AreEqual("ok", callResult);

            retries = 200;

            while (retries-- > 0 && fromWorker == null)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.AreEqual("ping", fromWorker);
        }

        [Test]
        public async Task WorkerShouldExchangeMessagesWithMainThread()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new DelayedRequester(0, "self.onmessage = function (event) { self.postMessage(event.data + ' world'); };"))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true });

            var context = BrowsingContext.New(config);
            var html = "<!doctype html><div id=result></div><script>var stage = 'new'; try { var worker = new Worker('https://example.com/worker.js'); stage = 'handler'; worker.onmessage = function(e) { document.querySelector('#result').textContent = e && e.data ? e.data : 'local'; }; worker.dispatchEvent(new Event('message')); stage = 'send'; worker.postMessage('hello'); stage = 'sent'; if (document.querySelector('#result').textContent !== 'local') { document.querySelector('#result').textContent = 'no-local'; } } catch (e) { document.querySelector('#result').textContent = 'ERR:' + stage + ':' + e; }</script>";
            var document = await context.OpenAsync(request => request.Content(html)).ConfigureAwait(false);

            await WaitForResultAsync(document, "hello world").ConfigureAwait(false);
            var result = document.QuerySelector("#result")?.TextContent;
            Assert.AreEqual("hello world", result);
        }

        [Test]
        public async Task WorkerShouldRequireResourceLoading()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop();
            var context = BrowsingContext.New(config);
            var html = "<!doctype html><div id=result></div><script>var ok = false; try { new Worker('/worker.js'); } catch (e) { ok = true; } document.querySelector('#result').textContent = ok ? 'true' : 'false';</script>";
            var document = await context.OpenAsync(request => request.Content(html)).ConfigureAwait(false);
            var result = document.QuerySelector("#result")?.TextContent;
            Assert.AreEqual("true", result);
        }

        [Test]
        [NonParallelizable]
        public async Task RejectedWorkersShouldNotLeaveRunningThreads()
        {
            using (var context = BrowsingContext.New(Configuration.Default.WithJs()))
            {
                var document = await context.OpenAsync(request => request.Content("<!doctype html>")).ConfigureAwait(false);
                Assert.Throws<DomException>(() => new AngleSharp.Js.Dom.Worker(document.DefaultView, "/worker.js"));
                var before = CountProcessThreads();

                for (var i = 0; i < 32; i++)
                {
                    Assert.Throws<DomException>(() => new AngleSharp.Js.Dom.Worker(document.DefaultView, "/worker.js"));
                }

                // Allow unrelated runtime threads without hiding one surviving loop per failure.
                Assert.Less(CountProcessThreads() - before, 16);
            }
        }

        private static Int32 CountProcessThreads()
        {
            using (var process = Process.GetCurrentProcess())
            {
                return process.Threads.Count;
            }
        }

        [Test]
        public async Task WorkerDirectPostToOwnerShouldRaiseMessage()
        {
            var config = Configuration.Default
                .WithJs()
                .WithEventLoop()
                .With(new DelayedRequester(0, ""))
                .WithDefaultLoader(new LoaderOptions { IsResourceLoadingEnabled = true });
            var context = BrowsingContext.New(config);
            var document = await context.OpenAsync(request => request.Content("<!doctype html><div></div>")).ConfigureAwait(false);
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");

            String result = null;
            worker.AddEventListener("message", (sender, ev) => result = (ev as AngleSharp.Dom.Events.MessageEvent)?.Data?.ToString(), false);
            worker.PostMessageToOwner("boot");

            var retries = 50;

            while (retries-- > 0 && result == null)
            {
                await Task.Delay(10).ConfigureAwait(false);
            }

            Assert.AreEqual("boot", result);
        }

        [Test]
        public async Task WorkerCallsAnOnmessageAssignedAsAGlobal()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "onmessage = function (e) { postMessage(e.data + '!'); };"));
            document.ExecuteScript("var w = new Worker('https://example.com/worker.js'); w.onmessage = function (e) { document.title = e.data; }; w.postMessage('hi');");

            Assert.IsTrue(await WaitFor(() => document.Title == "hi!"), document.Title);
        }

        [Test]
        public async Task WorkerGetsMessagesThroughItsEventListeners()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "addEventListener('message', function (e) { postMessage(e.data + '?' + (e instanceof MessageEvent)); });"));
            document.ExecuteScript("var w = new Worker('https://example.com/worker.js'); w.onmessage = function (e) { document.title = e.data; }; w.postMessage('hi');");

            Assert.IsTrue(await WaitFor(() => document.Title == "hi?true"), document.Title);
        }

        [Test]
        public async Task WorkerGetsTypedArraysAndViewsAsWhatTheyAre()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", @"
                onmessage = function (e) {
                    var d = e.data;
                    postMessage([
                        Object.prototype.toString.call(d.bytes) + ':' + d.bytes.join(),
                        Object.prototype.toString.call(d.shorts) + ':' + d.shorts.byteOffset + ':' + d.shorts.length + ':' + d.shorts.buffer.byteLength + ':' + d.shorts.join(),
                        Object.prototype.toString.call(d.view) + ':' + d.view.byteOffset + ':' + d.view.byteLength + ':' + d.view.getUint8(0),
                        Object.prototype.toString.call(d.buffer) + ':' + d.buffer.byteLength,
                        Object.prototype.toString.call(d.big) + ':' + d.big[0],
                        typeof d.n + ':' + d.n,
                    ].join('|'));
                };"));
            document.ExecuteScript(@"
                var w = new Worker('https://example.com/worker.js');
                w.onmessage = function (e) { document.title = e.data; };
                var shorts = new Int16Array(new ArrayBuffer(16), 4, 3);
                shorts.set([1, -2, 3]);
                var view = new DataView(new ArrayBuffer(8), 2, 4);
                view.setUint8(0, 7);
                w.postMessage({ bytes: new Uint8Array([1, 2, 3]), shorts: shorts, view: view, buffer: new ArrayBuffer(5), big: new BigInt64Array([-5n]), n: 12n });");

            Assert.IsTrue(await WaitFor(() => document.Title.Length > 0), document.Title);
            Assert.AreEqual("[object Uint8Array]:1,2,3|[object Int16Array]:4:3:16:1,-2,3|[object DataView]:2:4:7|[object ArrayBuffer]:5|[object BigInt64Array]:-5|bigint:12", document.Title);
        }

        [Test]
        public async Task PageGetsTypedArraysOfItsWorkerAsWhatTheyAre()
        {
            var document = await OpenWithSourcesAsync(("https://example.com/worker.js", "postMessage(new Float64Array([1.5, 2.5]));"));
            document.ExecuteScript("var w = new Worker('https://example.com/worker.js'); w.onmessage = function (e) { document.title = (e.data instanceof Float64Array) + ':' + e.data.join(); };");

            Assert.IsTrue(await WaitFor(() => document.Title.Length > 0), document.Title);
            Assert.AreEqual("true:1.5,2.5", document.Title);
        }

        [Test]
        public async Task WorkerHasTheServicesOfItsPage()
        {
            var console = new ConsoleLogger();
            var document = await OpenWithSourcesAsync(config => config.WithConsoleLogger(_ => console), ("https://example.com/worker.js", "console.log('from the worker');"));
            var worker = new AngleSharp.Js.Dom.Worker(document.DefaultView, "https://example.com/worker.js");

            Assert.IsTrue(await WaitFor(() => worker.IsInitialized || worker.StartupError != null));
            Assert.IsNull(worker.StartupError, worker.StartupError?.ToString());
            Assert.IsTrue(await WaitFor(() => console.Content.ToString().Contains("from the worker")), console.Content.ToString());
            worker.Terminate();
        }

        private static async Task WaitForResultAsync(AngleSharp.Dom.IDocument document, String expected)
        {
            var retries = 200;

            while (retries-- > 0)
            {
                var current = document.QuerySelector("#result")?.TextContent;

                if (String.Equals(current, expected, StringComparison.Ordinal))
                {
                    return;
                }

                await Task.Delay(10).ConfigureAwait(false);
            }
        }
    }
}

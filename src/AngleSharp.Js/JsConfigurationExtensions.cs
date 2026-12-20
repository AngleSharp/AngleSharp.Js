namespace AngleSharp
{
    using AngleSharp.Browser;
    using AngleSharp.Browser.Dom;
    using AngleSharp.Dom;
    using AngleSharp.Js;
    using AngleSharp.Js.Dom;
    using AngleSharp.Scripting;
    using System;

    /// <summary>
    /// Additional extensions for JavaScript scripting.
    /// </summary>
    public static class JsConfigurationExtensions
    {
        /// <summary>
        /// Includes a service to create a new console logger for the given context.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <param name="createLogger">The delegate to create a new logger.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithConsoleLogger(this IConfiguration configuration, Func<IBrowsingContext, IConsoleLogger> createLogger)
        {
            if (!configuration.Has<IConsoleLogger>())
            {
                configuration = configuration.With(createLogger);
            }

            return configuration;
        }

        /// <summary>
        /// Includes the thread-based JS event loop in the given context.
        /// A frame shares the loop of its page, any other window has its own.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithEventLoop(this IConfiguration configuration) =>
            configuration.WithEventLoop(CreateEventLoop);

        private static IEventLoop CreateEventLoop(IBrowsingContext context)
        {
            // a window opened by another one has a parent, too, but only a frame finds it as such
            var parent = context.FindChildFor("_parent");

            if (parent != null && !Object.ReferenceEquals(parent, context) && parent.GetService<IEventLoop>() is IEventLoop loop)
            {
                return new FrameEventLoop(loop, context);
            }

            return new JsEventLoop(context);
        }

        /// <summary>
        /// Includes some event loop in the given context.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <param name="loop">The existing loop to use.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithEventLoop(this IConfiguration configuration, IEventLoop loop) =>
            configuration.WithOnly(loop);

        /// <summary>
        /// Includes some lazy initialized event loop in the given context.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <param name="creator">The constructor function for the loop.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithEventLoop(this IConfiguration configuration, Func<IBrowsingContext, IEventLoop> creator) =>
            configuration.WithOnly(creator);

        /// <summary>
        /// Sets scripting to true, registers the JavaScript engine and returns
        /// a new configuration with the scripting service and possible
        /// auxiliary services, if not yet registered.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithJs(this IConfiguration configuration) =>
            configuration.WithJs(new JsScriptingOptions());

        /// <summary>
        /// Sets scripting to true, registers the JavaScript engine exposing the
        /// DOM surface the given registration declares instead of the one found
        /// by reflection, and returns a new configuration with the scripting
        /// service and possible auxiliary services, if not yet registered.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <param name="registration">Declares the DOM types exposed to script.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithJs(this IConfiguration configuration, DomRegistration registration) =>
            configuration.WithJs(new JsScriptingOptions
            {
                DomRegistration = registration ?? throw new ArgumentNullException(nameof(registration)),
            });

        /// <summary>
        /// Sets scripting to true, registers the JavaScript engine with the
        /// given options and returns a new configuration with the scripting
        /// service and possible auxiliary services, if not yet registered.
        /// </summary>
        /// <param name="configuration">The configuration to use.</param>
        /// <param name="options">The options tuning the engine.</param>
        /// <returns>The new configuration.</returns>
        public static IConfiguration WithJs(this IConfiguration configuration, JsScriptingOptions options)
        {
            var service = new JsScriptingService(options);
            var observer = new EventAttributeObserver(service);
            var handler = new JsNavigationHandler(service);

            return configuration
                .WithOnly(observer)
                .With(handler)
                .With(service)
                .With<IScriptValueCloner>(_ => new ScriptValueCloner())
                .With<ICustomElementHost>(_ => new CustomElementHost(service));
        }
    }
}

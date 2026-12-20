namespace AngleSharp.Js
{
    using System;
    using System.Diagnostics.CodeAnalysis;

    /// <summary>
    /// The DOM surface found by reflecting over the libraries of a context, which is what the
    /// engine exposes unless it got a <see cref="AngleSharp.Scripting.DomRegistration"/>.
    /// </summary>
    /// <remarks>
    /// Trimming removes the members of the DOM that only scripts use, and native code (AoT) has
    /// none of the generic instantiations reflection asks for, so a trimmed or natively compiled
    /// application turns this off (the package's build targets do that on publishing one) and
    /// gives a registration instead; the reflection is trimmed away then, too.
    /// </remarks>
    static class DomReflection
    {
        /// <summary>
        /// The name of the switch of <see cref="IsSupported"/>.
        /// </summary>
        public const String SwitchName = "AngleSharp.Js.DomReflection.IsSupported";

        /// <summary>
        /// The message of the members only the reflected surface uses.
        /// </summary>
        public const String Message = "The DOM surface found by reflection needs members of the DOM that trimming removes; a trimmed or natively compiled application gives a DomRegistration instead (WithJs(registration)).";

        /// <summary>
        /// Why the conversion of an argument or result may reflect with a registration, too.
        /// </summary>
        public const String ConversionOfDeclaredTypes = "Best effort with a registration: the type is one of a parameter or result of the DOM, which AngleSharp.Core hands over without trimming annotations (DomArgumentReader.Convert), so its members can't be asked for here; code for an instantiation over a reference type is always there, over a value type only if the application has it.";

        /// <summary>
        /// Why the conversions of a WebIDL union may be read with a registration, too.
        /// </summary>
        public const String UnionConversions = "Best effort with a registration: the implicit operators of a union are public static members of its type, which AngleSharp.Core hands over without trimming annotations, so they are only there if the application uses them.";

        /// <summary>
        /// Why the Invoke method of a delegate type is there to read.
        /// </summary>
        public const String DelegateInvoke = "Invoke is how a delegate is called: trimming keeps it on every delegate type it keeps, and a delegate type is a reference type, for which shared code exists.";

        /// <summary>
        /// Why a callback can be built as an expression.
        /// </summary>
        public const String CallbackExpression = "The members the expression calls by name are kept by the DynamicDependency attributes and are no generic methods; native code (AoT) interprets the expression, and the arrays it makes are of reference types.";

        /// <summary>
        /// Why the interfaces of a DOM class are there to read with a registration, too.
        /// </summary>
        public const String InterfacesOfDomTypes = "The interfaces naming a DOM class are the ones the members of the DOM are typed by, which a registration calls, so trimming keeps them for every class implementing one; with no registration this runs only when IsSupported.";

        /// <summary>
        /// Gets if the reflected surface may be used, i.e. the application is neither trimmed nor
        /// natively compiled.
        /// </summary>
        [FeatureSwitchDefinition(SwitchName)]
        [FeatureGuard(typeof(RequiresUnreferencedCodeAttribute))]
        [FeatureGuard(typeof(RequiresDynamicCodeAttribute))]
        public static Boolean IsSupported { get; } = !AppContext.TryGetSwitch(SwitchName, out var enabled) || enabled;

        /// <summary>
        /// Gets the error for a context without a registration where there is no reflection.
        /// </summary>
        public static Exception NotSupported() => new NotSupportedException(
            "This application is trimmed or natively compiled, so the DOM can't be found by reflection: give the DOM a registration, e.g. WithJs(DomRegistrations.Combine(...)).");
    }
}

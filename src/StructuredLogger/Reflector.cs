using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.Build.Framework;
#if NET8_0_OR_GREATER
using System.Diagnostics.CodeAnalysis;
#endif
#if NET8_0_OR_GREATER && Issue834IsFixed
using System.Runtime.CompilerServices;
#endif

namespace Microsoft.Build.Logging.StructuredLogger
{
    public class Reflector
    {
#if NET8_0_OR_GREATER && Issue834IsFixed
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicMethods, typeof(LazyFormattedBuildEventArgs))]
        static Reflector()
        {
            if (typeof(LazyFormattedBuildEventArgs).GetProperty("RawArguments", BindingFlags.Instance | BindingFlags.NonPublic) is not null)
            {
                useRawArguments = true;
            }
            else if (typeof(LazyFormattedBuildEventArgs).GetField("argumentsOrFormattedMessage", BindingFlags.Instance | BindingFlags.NonPublic) is not null)
            {
                useArgumentsOrFormattedMessage = true;
            }
        }

        static bool useRawArguments;
        static bool useArgumentsOrFormattedMessage;

        [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_RawArguments")]
        private extern static object[] GetRawArguments(LazyFormattedBuildEventArgs args);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "argumentsOrFormattedMessage")]
        private extern static ref object GetSetRawArgumentsOrFormattedMessage(LazyFormattedBuildEventArgs args);
        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "arguments")]
        private extern static ref object[] GetSetRawArguments(LazyFormattedBuildEventArgs args);

        public static object[] GetArguments(LazyFormattedBuildEventArgs args)
        {
            if (useRawArguments)
            {
                return GetRawArguments(args);
            }
            else if (useArgumentsOrFormattedMessage)
            {
                return (object[])GetSetRawArgumentsOrFormattedMessage(args);
            }

            return GetSetRawArguments(args);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "message")]
        private extern static ref string GetSetMessage(BuildEventArgs args);
        public static string GetMessage(BuildEventArgs args)
        {
            return GetSetMessage(args);
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "senderName")]
        private extern static ref string GetSetSenderName(BuildEventArgs args);
        public static void SetSenderName(BuildEventArgs args, string senderName)
        {
            GetSetSenderName(args) = senderName;
        }

        [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "timestamp")]
        private extern static ref DateTime GetSetTimestamp(BuildEventArgs args);
        public static void SetTimestamp(BuildEventArgs args, DateTime timestamp)
        {
            GetSetTimestamp(args) = timestamp;
        }
#else
        static Reflector()
        {
            string fieldName = "argumentsOrFormattedMessage";
            FieldInfo field = typeof(LazyFormattedBuildEventArgs).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is not null)
            {
                argumentsOrFormattedMessageGetter = GetFieldAccessor<LazyFormattedBuildEventArgs, object>(fieldName);
            }
            else
            {
                fieldName = "arguments";
                field = typeof(LazyFormattedBuildEventArgs).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
                if (field is not null)
                {
                    argumentsGetter = GetFieldAccessor<LazyFormattedBuildEventArgs, object[]>(fieldName);
                }
            }

            var rawArgumentsPropertyInfo =
                typeof(LazyFormattedBuildEventArgs).GetProperty("RawArguments", BindingFlags.Instance | BindingFlags.NonPublic);
            if (rawArgumentsPropertyInfo is not null)
            {
                lazyFormattedBuildEventArgs_RawArgumentsGetter = (Func<LazyFormattedBuildEventArgs, object[]>)Delegate.CreateDelegate(
                    typeof(Func<LazyFormattedBuildEventArgs, object[]>),
                    rawArgumentsPropertyInfo.GetMethod);
            }
        }

        private static Func<LazyFormattedBuildEventArgs, object[]> argumentsGetter;
        private static Func<LazyFormattedBuildEventArgs, object> argumentsOrFormattedMessageGetter;
        private static Func<LazyFormattedBuildEventArgs, object[]> lazyFormattedBuildEventArgs_RawArgumentsGetter;

        public static object[] GetArguments(LazyFormattedBuildEventArgs args)
        {
            if (lazyFormattedBuildEventArgs_RawArgumentsGetter is not null)
            {
                return lazyFormattedBuildEventArgs_RawArgumentsGetter(args);
            }
            else if (argumentsOrFormattedMessageGetter is not null)
            {
                return (object[])argumentsOrFormattedMessageGetter(args);
            }

            return argumentsGetter(args);
        }

        private static Func<BuildEventArgs, string> messageGetter = GetFieldAccessor<BuildEventArgs, string>("message");
        public static string GetMessage(BuildEventArgs args)
        {
            return messageGetter(args);
        }

        private static Action<BuildEventArgs, string> senderNameSetter = GetFieldSetter<BuildEventArgs, string>("senderName");
        public static void SetSenderName(BuildEventArgs args, string senderName)
        {
            senderNameSetter(args, senderName);
        }

        private static Action<BuildEventArgs, DateTime> timeStampSetter = GetFieldSetter<BuildEventArgs, DateTime>("timestamp");
        public static void SetTimestamp(BuildEventArgs args, DateTime timestamp)
        {
            timeStampSetter(args, timestamp);
        }

        private static Action<BuildMessageEventArgs, string> fileSetter = GetFieldSetter<BuildMessageEventArgs, string>("file");
        public static void SetFile(BuildMessageEventArgs args, string file)
        {
            fileSetter(args, file);
        }

        private static Action<BuildMessageEventArgs, int> lineNumberSetter = GetFieldSetter<BuildMessageEventArgs, int>("lineNumber");
        public static void SetLineNumber(BuildMessageEventArgs args, int lineNumber)
        {
            lineNumberSetter(args, lineNumber);
        }

        private static Action<BuildMessageEventArgs, int> columnNumberSetter = GetFieldSetter<BuildMessageEventArgs, int>("columnNumber");
        public static void SetColumnNumber(BuildMessageEventArgs args, int columnNumber)
        {
            columnNumberSetter(args, columnNumber);
        }

        private static Func<T, R> GetFieldAccessor<
#if NET8_0_OR_GREATER
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicFields)]
#endif
            T, R>(string fieldName)
        {
            ParameterExpression param = Expression.Parameter(typeof(T), "instance");
            FieldInfo field = typeof(T).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(typeof(T).FullName, fieldName);
            MemberExpression member = Expression.Field(param, field);
            LambdaExpression lambda = Expression.Lambda(typeof(Func<T, R>), member, param);
            Func<T, R> compiled = (Func<T, R>)lambda.Compile();
            return compiled;
        }

        private static Action<T, R> GetFieldSetter<
#if NET8_0_OR_GREATER
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.NonPublicFields)]
#endif
            T, R>(string fieldName)
        {
            ParameterExpression instance = Expression.Parameter(typeof(T), "instance");
            ParameterExpression value = Expression.Parameter(typeof(R), "value");
            FieldInfo field = typeof(T).GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(typeof(T).FullName, fieldName);
            MemberExpression member = Expression.Field(instance, field);
            BinaryExpression assign = Expression.Assign(member, value);
            LambdaExpression lambda = Expression.Lambda<Action<T, R>>(assign, instance, value);
            Action<T, R> compiled = (Action<T, R>)lambda.Compile();
            return compiled;
        }
#endif

        // Keyed by type, because ItemDictionary<ProjectItemInstance> and ItemDictionary<ProjectItem>
        // can both be logged in the same process and each needs its own MethodInfo.
        private static readonly ConcurrentDictionary<Type, MethodInfo> enumerateItemsPerTypeMethods = new();

#if NET8_0_OR_GREATER
        [DynamicDependency("EnumerateItemsPerType", "Microsoft.Build.Collections.ItemDictionary`1", "Microsoft.Build")]
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2035",
            Justification = "An app that doesn't reference Microsoft.Build never logs an ItemDictionary.")]
#endif
        public static MethodInfo GetEnumerateItemsPerTypeMethod(Type itemDictionary)
        {
            return enumerateItemsPerTypeMethods.GetOrAdd(itemDictionary, static type => FindEnumerateItemsPerTypeMethod(type));
        }

#if NET8_0_OR_GREATER
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2070",
            Justification = "The reflected ItemDictionary method is preserved by the DynamicDependency attribute.")]
#endif
        internal static MethodInfo FindEnumerateItemsPerTypeMethod(Type itemDictionary)
        {
            foreach (var method in itemDictionary.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var parameters = method.GetParameters();
                if (method.Name == "EnumerateItemsPerType" &&
                    method.ReturnType == typeof(void) &&
                    parameters.Length == 1 &&
                    IsItemTypeCallback(parameters[0].ParameterType))
                {
                    return method;
                }
            }

            return null;
        }

        private static bool IsItemTypeCallback(Type callbackType)
        {
            if (!callbackType.IsGenericType || callbackType.GetGenericTypeDefinition() != typeof(Action<,>))
            {
                return false;
            }

            var callbackArguments = callbackType.GetGenericArguments();
            return callbackArguments[0] == typeof(string) &&
                typeof(IEnumerable).IsAssignableFrom(callbackArguments[1]);
        }

        private static readonly ConcurrentDictionary<Type, (Func<object, string> name, Func<object, string> value)> propertyAccessors = new();

        /// <summary>
        /// Reads the name and value of a ProjectPropertyInstance, ProjectProperty or ProjectMetadata.
        /// They are defined in Microsoft.Build.dll, which this library doesn't reference.
        /// </summary>
#if NET8_0_OR_GREATER
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Microsoft.Build.Execution.ProjectPropertyInstance", "Microsoft.Build")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Microsoft.Build.Evaluation.ProjectProperty", "Microsoft.Build")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Microsoft.Build.Evaluation.ProjectMetadata", "Microsoft.Build")]
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2035",
            Justification = "An app that doesn't reference Microsoft.Build never logs these types.")]
#endif
        internal static bool TryGetPropertyNameAndValue(object property, out string name, out string value)
        {
            name = null;
            value = null;

            if (property == null)
            {
                return false;
            }

            var accessors = propertyAccessors.GetOrAdd(
                property.GetType(),
                static type => (GetPropertyAccessor<string>(type, "Name"), GetPropertyAccessor<string>(type, "EvaluatedValue")));
            if (accessors.name == null || accessors.value == null)
            {
                return false;
            }

            name = accessors.name(property);
            value = accessors.value(property);
            return true;
        }

        private static readonly ConcurrentDictionary<Type, (Func<object, string> include, Func<object, IEnumerable> metadata)> itemAccessors = new();

        /// <summary>
        /// Reads the include and metadata of a ProjectItem, which is logged when a project is evaluated
        /// through a ProjectCollection. Unlike ProjectItemInstance, it doesn't implement ITaskItem.
        /// </summary>
#if NET8_0_OR_GREATER
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, "Microsoft.Build.Evaluation.ProjectItem", "Microsoft.Build")]
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2035",
            Justification = "An app that doesn't reference Microsoft.Build never logs this type.")]
#endif
        internal static bool TryGetItemIncludeAndMetadata(object item, out string include, out IEnumerable metadata)
        {
            include = null;
            metadata = null;

            if (item == null)
            {
                return false;
            }

            var accessors = itemAccessors.GetOrAdd(
                item.GetType(),
                static type => (GetPropertyAccessor<string>(type, "EvaluatedInclude"), GetPropertyAccessor<IEnumerable>(type, "Metadata")));
            if (accessors.include == null || accessors.metadata == null)
            {
                return false;
            }

            include = accessors.include(item);
            metadata = accessors.metadata(item);
            return true;
        }

#if NET8_0_OR_GREATER
        [UnconditionalSuppressMessage(
            "Trimming",
            "IL2070",
            Justification = "The reflected properties are preserved by the DynamicDependency attributes on the callers.")]
#endif
        private static Func<object, T> GetPropertyAccessor<T>(Type type, string propertyName) where T : class
        {
            var property = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public);
            if (property == null || !typeof(T).IsAssignableFrom(property.PropertyType))
            {
                return null;
            }

            var instance = Expression.Parameter(typeof(object), "instance");
            var body = Expression.Property(Expression.Convert(instance, property.DeclaringType), property);
            return Expression.Lambda<Func<object, T>>(body, instance).Compile();
        }
    }
}

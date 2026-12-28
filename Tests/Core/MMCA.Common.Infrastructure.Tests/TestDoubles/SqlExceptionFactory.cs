using System.Reflection;
using Microsoft.Data.SqlClient;

namespace MMCA.Common.Infrastructure.Tests.TestDoubles;

/// <summary>
/// Builds a genuine <see cref="SqlException"/> through the provider's own non-public factory, because
/// the type has no public constructor and cannot otherwise be produced without a server. If a provider
/// upgrade ever moves that factory the calling test FAILS, naming the factory: a skip would silently
/// leave the number-based checks untested for as long as nobody read the skip count.
/// </summary>
internal static class SqlExceptionFactory
{
    /// <summary>Builds a <see cref="SqlException"/> carrying one error with the given number and text.</summary>
    /// <param name="number">The server's error number.</param>
    /// <param name="message">The server's text.</param>
    /// <returns>The exception.</returns>
    public static SqlException Create(int number, string message)
    {
        var exception = TryCreate(number, message);
        if (exception is null)
        {
            Assert.Fail(
                "Microsoft.Data.SqlClient no longer exposes the non-public SqlException factory this helper builds its "
                + "exceptions through; repair SqlExceptionFactory for the new provider version.");
        }

        return exception;
    }

    private static SqlException? TryCreate(int number, string message)
    {
        try
        {
            var errorConstructor = typeof(SqlError)
                .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(candidate =>
                {
                    var parameters = candidate.GetParameters();
                    return parameters.Length >= 7
                        && parameters[0].ParameterType == typeof(int)
                        && parameters[1].ParameterType == typeof(byte)
                        && parameters[2].ParameterType == typeof(byte)
                        && parameters[3].ParameterType == typeof(string)
                        && parameters[4].ParameterType == typeof(string)
                        && parameters[5].ParameterType == typeof(string)
                        && parameters[6].ParameterType == typeof(int);
                });

            var collectionConstructor = typeof(SqlErrorCollection)
                .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
                .FirstOrDefault(candidate => candidate.GetParameters().Length == 0);

            var addMethod = typeof(SqlErrorCollection)
                .GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance, [typeof(SqlError)]);

            var createException = typeof(SqlException)
                .GetMethod(
                    "CreateException",
                    BindingFlags.NonPublic | BindingFlags.Static,
                    [typeof(SqlErrorCollection), typeof(string)]);

            if (errorConstructor is null || collectionConstructor is null || addMethod is null || createException is null)
                return null;

            var arguments = new object?[errorConstructor.GetParameters().Length];
            arguments[0] = number;
            arguments[1] = (byte)0;
            arguments[2] = (byte)14;
            arguments[3] = "server";
            arguments[4] = message;
            arguments[5] = "procedure";
            arguments[6] = 0;

            for (var index = 7; index < arguments.Length; index++)
            {
                var parameter = errorConstructor.GetParameters()[index];
                arguments[index] = parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType)
                    : null;
            }

            var error = (SqlError)errorConstructor.Invoke(arguments);
            var collection = collectionConstructor.Invoke(null);
            addMethod.Invoke(collection, [error]);

            return createException.Invoke(null, [collection, "16.0.0"]) as SqlException;
        }
        catch (Exception exception) when (exception is TargetInvocationException or MissingMethodException or InvalidCastException or ArgumentException)
        {
            return null;
        }
    }
}

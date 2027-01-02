using Microsoft.FSharp.Control;
using Microsoft.FSharp.Core;

namespace Verso.FSharp.Helpers;

/// <summary>
/// Formats F# values for display and resolves async/Task values.
/// </summary>
internal static class FSharpValueFormatter
{
    /// <summary>
    /// Formats an object for display output. Uses <c>sprintf "%A"</c> style formatting
    /// for F# types when possible, falling back to <c>.ToString()</c>.
    /// </summary>
    public static string FormatValue(object? value)
    {
        if (value is null)
            return "null";

        // Unit type renders as empty
        if (value is Unit)
            return "";

        return value.ToString() ?? "";
    }

    /// <summary>
    /// Detects and awaits <see cref="Task"/>, <see cref="Task{T}"/> and <see cref="FSharpAsync{T}"/>
    /// values. Returns the resolved value, <c>null</c> for a task that has no result, or the
    /// original if not async. Cancelling <paramref name="ct"/> ends the wait, whether or not the
    /// task itself ever finishes.
    /// </summary>
    public static async Task<object?> ResolveAsyncValue(object? value, CancellationToken ct)
    {
        if (value is null)
            return null;

        if (value is Task task)
        {
            await task.WaitAsync(ct).ConfigureAwait(false);
            return ReadTaskResult(task);
        }

        // Handle FSharpAsync<T> -- convert to Task and await
        var valueType = value.GetType();
        if (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(FSharpAsync<>))
        {
            try
            {
                // FSharpAsync.StartAsTask(async, ?, cancellationToken)
                var elementType = valueType.GetGenericArguments()[0];
                var startAsTaskMethod = typeof(FSharpAsync)
                    .GetMethods()
                    .FirstOrDefault(m =>
                        m.Name == "StartAsTask" &&
                        m.GetParameters().Length == 3);

                if (startAsTaskMethod is not null)
                {
                    var genericMethod = startAsTaskMethod.MakeGenericMethod(elementType);
                    var resultTask = (Task)genericMethod.Invoke(null, new object?[]
                    {
                        value,
                        FSharpOption<TaskCreationOptions>.None,
                        FSharpOption<CancellationToken>.Some(ct)
                    })!;

                    await resultTask.WaitAsync(ct).ConfigureAwait(false);
                    var resultProp = resultTask.GetType().GetProperty("Result");
                    return resultProp?.GetValue(resultTask);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // If reflection-based async resolution fails, return original value
            }
        }

        return value;
    }

    /// <summary>
    /// Reads the result of a task that has completed successfully, or <c>null</c> if it has none.
    /// </summary>
    private static object? ReadTaskResult(Task task)
    {
        // A task is often not a Task<T> itself. One that had to wait for something is an internal
        // type derived from it, such as the state machine of an async method, so the result is
        // looked for on the base types too.
        for (var type = task.GetType(); type is not null; type = type.BaseType)
        {
            if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Task<>))
                continue;

            // An async method that returns a plain Task runs as a Task<VoidTaskResult>. That type
            // is internal to the runtime and stands for having no result, so it is known by name.
            if (type.GetGenericArguments()[0].FullName == "System.Threading.Tasks.VoidTaskResult")
                return null;

            return type.GetProperty(nameof(Task<object>.Result))!.GetValue(task);
        }

        return null;
    }
}

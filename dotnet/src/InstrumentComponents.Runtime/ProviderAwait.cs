using System.Runtime.CompilerServices;

namespace InstrumentComponents.Runtime;

// External ValueTasks may execute a provider-owned source as they are observed.
// Shadow each synchronous awaiter operation without keeping a thread guard
// while the async method is suspended.
internal static class ProviderAwait
{
    internal static Awaiter Observe(ValueTask task) => new(task.ConfigureAwait(false).GetAwaiter());
    internal static Awaiter<T> Observe<T>(ValueTask<T> task) => new(task.ConfigureAwait(false).GetAwaiter());

    internal readonly struct Awaiter(ConfiguredValueTaskAwaitable.ConfiguredValueTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public Awaiter GetAwaiter() => this;
        public bool IsCompleted
        {
            get
            {
                using var shadow = CatalogInvocationFrame.ShadowSynchronous();
                return inner.IsCompleted;
            }
        }
        public void GetResult()
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            inner.GetResult();
        }
        public void OnCompleted(Action continuation)
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            inner.OnCompleted(continuation);
        }
        public void UnsafeOnCompleted(Action continuation)
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            inner.UnsafeOnCompleted(continuation);
        }
    }

    internal readonly struct Awaiter<T>(ConfiguredValueTaskAwaitable<T>.ConfiguredValueTaskAwaiter inner) : ICriticalNotifyCompletion
    {
        public Awaiter<T> GetAwaiter() => this;
        public bool IsCompleted
        {
            get
            {
                using var shadow = CatalogInvocationFrame.ShadowSynchronous();
                return inner.IsCompleted;
            }
        }
        public T GetResult()
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            return inner.GetResult();
        }
        public void OnCompleted(Action continuation)
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            inner.OnCompleted(continuation);
        }
        public void UnsafeOnCompleted(Action continuation)
        {
            using var shadow = CatalogInvocationFrame.ShadowSynchronous();
            inner.UnsafeOnCompleted(continuation);
        }
    }
}

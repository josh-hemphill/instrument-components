use super::*;
/// Do not execute arbitrary opaque panic-payload destruction on a terminal path.
/// Common string payloads have known-safe destructors. Foreign payload retention
/// is exceptional failure containment, not a recoverable successful release.
pub(crate) fn discard_panic(payload: Box<dyn std::any::Any + Send>) {
    if !payload.is::<String>() && !payload.is::<&'static str>() {
        std::mem::forget(payload);
    }
}
pub(crate) fn catch_provider_panic<T>(action: impl FnOnce() -> T, message: &str) -> Result<T> {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(action)).map_err(|payload| {
        discard_panic(payload);
        error(ErrorKind::DriverContractViolation, message)
    })
}
// Provider futures are polled and destroyed separately, before an enclosing
// async generator can unwind through an unprotected provider destructor.
#[cfg(feature = "async")]
pub(crate) struct ProviderCompletion<T> {
    pub result: Result<T>,
    pub destruction: Result<()>,
}
#[cfg(feature = "async")]
impl<T> ProviderCompletion<T> {
    pub fn into_result(self) -> Result<T> {
        match self.destruction {
            Ok(()) => self.result,
            Err(mut destruction) => {
                if let Err(primary) = self.result {
                    destruction.message = format!("{primary}; {}", destruction.message);
                }
                // Destruction failure is never trusted untouched-dispatch proof.
                Err(destruction)
            }
        }
    }
}
#[cfg(feature = "async")]
pub(crate) fn provider_completion<F, T>(future: F, phase: &'static str) -> CheckedFuture<F>
where
    F: std::future::Future<Output = Result<T>>,
{
    CheckedFuture {
        future: Some(Box::pin(future)),
        phase,
    }
}
#[cfg(feature = "async")]
pub(crate) async fn checked_future<F, T>(future: F, phase: &'static str) -> Result<T>
where
    F: std::future::Future<Output = Result<T>>,
{
    provider_completion(future, phase).await.into_result()
}
#[cfg(feature = "async")]
pub(crate) struct CheckedFuture<F> {
    future: Option<std::pin::Pin<Box<F>>>,
    phase: &'static str,
}
#[cfg(feature = "async")]
impl<F, T> std::future::Future for CheckedFuture<F>
where
    F: std::future::Future<Output = Result<T>>,
{
    type Output = ProviderCompletion<T>;
    fn poll(
        self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<Self::Output> {
        let this = self.get_mut();
        let polled = catch_provider_panic(
            || {
                this.future
                    .as_mut()
                    .expect("future polled after terminal")
                    .as_mut()
                    .poll(cx)
            },
            this.phase,
        );
        let result = match polled {
            Ok(std::task::Poll::Pending) => return std::task::Poll::Pending,
            Ok(std::task::Poll::Ready(result)) => result,
            Err(failure) => {
                instrument_api::cancellation::invalidate_admission_proof();
                Err(failure)
            }
        };
        let destruction = catch_provider_panic(
            || drop(this.future.take()),
            "provider future destruction panicked",
        );
        if destruction.is_err() {
            instrument_api::cancellation::invalidate_admission_proof();
        }
        std::task::Poll::Ready(ProviderCompletion {
            result,
            destruction,
        })
    }
}
#[cfg(feature = "async")]
impl<F> Drop for CheckedFuture<F> {
    fn drop(&mut self) {
        if catch_provider_panic(
            || drop(self.future.take()),
            "provider future destruction panicked",
        )
        .is_err()
        {
            instrument_api::cancellation::invalidate_admission_proof();
        }
    }
}
pub(crate) fn release_backend<T: ?Sized>(
    mut backend: Box<T>,
    close: impl FnOnce(&mut T) -> Result<()>,
) -> Result<()> {
    let _resource_cancellation = instrument_api::cancellation::Scope::enter(Arc::new(|| false));
    // Catch the mutable-borrow close first, before owned destruction can unwind.
    let released = catch_provider_panic(|| close(&mut *backend), "resource close panicked")
        .and_then(|value| value);
    let destroyed = catch_provider_panic(|| drop(backend), "resource destruction panicked");
    match (released, destroyed) {
        (Err(mut first), Err(second)) => {
            first.message.push_str("; ");
            first.message.push_str(&second.message);
            Err(first)
        }
        (Err(failure), _) | (_, Err(failure)) => Err(failure),
        _ => Ok(()),
    }
}

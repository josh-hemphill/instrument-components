//! Cooperative synchronous invocation control. A bounded I/O is always drained.
use crate::{DriverError, ErrorKind, Result};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    Arc,
};
#[derive(Clone, Default)]
pub struct CancellationFlag(Arc<AtomicBool>);
impl CancellationFlag {
    pub fn cancel(&self) {
        self.0.store(true, Ordering::Release);
    }
    pub fn is_cancelled(&self) -> bool {
        self.0.load(Ordering::Acquire)
    }
    pub fn enter(&self) -> Scope {
        let flag = self.clone();
        Scope::enter(Arc::new(move || flag.is_cancelled()))
    }
}
type Probe = Arc<dyn Fn() -> bool + Send + Sync>;
// A resource close may run during TLS destruction after an older cancellation
// TLS key was already destroyed. Scoped probes therefore use thread identities
// in a static registry whose storage has no destructor-order dependency.
fn probes() -> &'static std::sync::Mutex<std::collections::HashMap<std::thread::ThreadId, Probe>> {
    static PROBES: std::sync::OnceLock<
        std::sync::Mutex<std::collections::HashMap<std::thread::ThreadId, Probe>>,
    > = std::sync::OnceLock::new();
    PROBES.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()))
}
/// Captured cooperative stop authority; no runtime execution context or provider
/// lease. Evaluated probes must remain pure and thread safe.
#[derive(Clone)]
pub struct CancellationSnapshot(Option<Probe>);
impl CancellationSnapshot {
    pub fn is_cancelled(&self) -> bool {
        self.0.as_ref().is_some_and(|probe| probe())
    }
}
pub fn capture() -> CancellationSnapshot {
    CancellationSnapshot(
        probes()
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .get(&std::thread::current().id())
            .cloned(),
    )
}
pub struct Scope(Option<Probe>, std::marker::PhantomData<std::rc::Rc<()>>);
impl Scope {
    /// Runtime workers can observe abandonment without transferring a thread-local scope.
    /// This guard remains on its creating thread and should be dropped in nested order.
    pub fn enter(probe: Arc<dyn Fn() -> bool + Send + Sync>) -> Self {
        let previous = probes()
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .insert(std::thread::current().id(), probe);
        Self(previous, std::marker::PhantomData)
    }
}
impl Drop for Scope {
    fn drop(&mut self) {
        let displaced = {
            let mut probes = probes().lock().unwrap_or_else(|p| p.into_inner());
            let thread = std::thread::current().id();
            match self.0.take() {
                Some(previous) => probes.insert(thread, previous),
                None => probes.remove(&thread),
            }
        };
        drop(displaced); // probe destructors may invoke foreign code: no registry lock
    }
}
pub fn check(dispatched: bool) -> Result<()> {
    let probe = probes()
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .get(&std::thread::current().id())
        .cloned();
    let cancelled = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        probe.is_some_and(|probe| probe())
    }))
    .map_err(|payload| {
        if !payload.is::<String>() && !payload.is::<&'static str>() {
            std::mem::forget(payload);
        }
        DriverError::new(
            ErrorKind::DriverContractViolation,
            "invocation cancellation probe failed",
        )
    })?;
    if cancelled {
        Err(DriverError::new(
            if dispatched {
                ErrorKind::Cancelled
            } else {
                ErrorKind::CancelledBeforeDispatch
            },
            "invocation cancelled; in-flight bounded I/O must drain",
        ))
    } else {
        Ok(())
    }
}

/// Optional proof from an SDK transport: queued or granted admission is untouched.
/// Unknown third-party futures retain conservative cancellation quarantine.
#[derive(Clone, Default)]
pub struct DispatchProgress(Arc<std::sync::atomic::AtomicU8>);
fn progress_registry(
) -> &'static std::sync::Mutex<std::collections::HashMap<std::thread::ThreadId, DispatchProgress>> {
    static REGISTRY: std::sync::OnceLock<
        std::sync::Mutex<std::collections::HashMap<std::thread::ThreadId, DispatchProgress>>,
    > = std::sync::OnceLock::new();
    REGISTRY.get_or_init(|| std::sync::Mutex::new(std::collections::HashMap::new()))
}
fn current_progress() -> Option<DispatchProgress> {
    progress_registry()
        .lock()
        .unwrap_or_else(|p| p.into_inner())
        .get(&std::thread::current().id())
        .cloned()
}
struct ProgressScope(
    Option<DispatchProgress>,
    std::marker::PhantomData<std::rc::Rc<()>>,
);
impl Drop for ProgressScope {
    fn drop(&mut self) {
        let mut registry = progress_registry()
            .lock()
            .unwrap_or_else(|p| p.into_inner());
        let thread = std::thread::current().id();
        match self.0.take() {
            Some(previous) => {
                registry.insert(thread, previous);
            }
            None => {
                registry.remove(&thread);
            }
        }
    }
}
impl DispatchProgress {
    /// The runtime seeds eligibility from the actual top-level backend. Nested
    /// procedural delegation cannot elevate an opaque outer invocation.
    pub fn for_backend(verified_protocol: bool) -> Self {
        Self(Arc::new(std::sync::atomic::AtomicU8::new(
            if verified_protocol { 3 } else { 0 },
        )))
    }

    pub fn verified_admission_only(&self) -> bool {
        self.0.load(Ordering::Acquire) == 1
    }
    /// A host failure revokes untouched proof without asserting wire traffic.
    pub fn invalidate_admission_proof(&self) {
        let mut current = self.0.load(Ordering::Acquire);
        while current == 1 || current == 3 {
            match self
                .0
                .compare_exchange_weak(current, 0, Ordering::AcqRel, Ordering::Acquire)
            {
                Ok(_) => break,
                Err(observed) => current = observed,
            }
        }
    }
    fn enter(&self) -> ProgressScope {
        let previous = progress_registry()
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .insert(std::thread::current().id(), self.clone());
        ProgressScope(previous, std::marker::PhantomData)
    }
}
/// SDK transports may prove untouched queued or granted admission. Only opted-in
/// procedural execution can become proven; opaque state0 and dispatched state2
/// remain conservative. A proof can never erase an earlier mutation or I/O.
pub fn verified_admission_untouched() {
    if let Some(progress) = current_progress() {
        let _ = progress
            .0
            .compare_exchange(3, 1, Ordering::AcqRel, Ordering::Acquire);
    }
}
/// Compatibility spelling for a verified untouched queue wait.
pub fn verified_admission_pending() {
    verified_admission_untouched();
}
/// Must precede every I/O, owned-state mutation attempt or commit; proof cannot erase this state.
pub fn dispatching() {
    if let Some(progress) = current_progress() {
        progress.0.store(2, Ordering::Release);
    }
}
/// Revoke current untouched proof after an internal host failure. This does not
/// claim that device I/O occurred and cannot erase known dispatch evidence.
pub fn invalidate_admission_proof() {
    if let Some(progress) = current_progress() {
        progress.invalidate_admission_proof();
    }
}
/// Install progress during both polling and future destruction; unrelated native
/// tasks cannot inherit it. Drop-time provider work must update this same proof.
pub fn with_progress<F: std::future::Future>(
    progress: DispatchProgress,
    future: F,
) -> impl std::future::Future<Output = F::Output> {
    ProgressFuture {
        progress,
        future: Some(Box::pin(future)),
    }
}
struct ProgressFuture<F> {
    progress: DispatchProgress,
    future: Option<std::pin::Pin<Box<F>>>,
}
impl<F: std::future::Future> std::future::Future for ProgressFuture<F> {
    type Output = F::Output;
    fn poll(
        self: std::pin::Pin<&mut Self>,
        cx: &mut std::task::Context<'_>,
    ) -> std::task::Poll<Self::Output> {
        let this = self.get_mut();
        let _scope = this.progress.enter();
        this.future
            .as_mut()
            .expect("progress future polled after terminal")
            .as_mut()
            .poll(cx)
    }
}
impl<F> Drop for ProgressFuture<F> {
    fn drop(&mut self) {
        let _scope = self.progress.enter();
        if let Err(payload) =
            std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| drop(self.future.take())))
        {
            self.progress.invalidate_admission_proof();
            if !payload.is::<String>() && !payload.is::<&'static str>() {
                std::mem::forget(payload);
            }
        }
    }
}

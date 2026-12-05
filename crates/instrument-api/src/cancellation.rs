//! Cooperative synchronous invocation control. A bounded I/O is always drained.
use crate::{DriverError, ErrorKind, Result};
use std::{
    cell::RefCell,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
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
thread_local! {static CURRENT: RefCell<Option<Arc<dyn Fn()->bool + Send + Sync>>> = RefCell::new(None);}
pub struct Scope(
    Option<Arc<dyn Fn() -> bool + Send + Sync>>,
    std::marker::PhantomData<std::rc::Rc<()>>,
);
impl Scope {
    /// Runtime workers can observe abandonment without transferring a thread-local scope.
    pub fn enter(probe: Arc<dyn Fn() -> bool + Send + Sync>) -> Self {
        Self(
            CURRENT.with(|c| c.replace(Some(probe))),
            std::marker::PhantomData,
        )
    }
}
impl Drop for Scope {
    fn drop(&mut self) {
        CURRENT.with(|c| c.replace(self.0.take()));
    }
}
pub fn check(dispatched: bool) -> Result<()> {
    if CURRENT.with(|c| c.borrow().as_ref().is_some_and(|p| p())) {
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

/// Optional proof from an SDK transport: a pending admission has performed no I/O.
/// Unknown third-party futures retain conservative cancellation quarantine.
#[derive(Clone, Default)]
pub struct DispatchProgress(Arc<std::sync::atomic::AtomicU8>);
thread_local! {static PROGRESS:RefCell<Option<DispatchProgress>>=const { RefCell::new(None) };}
struct ProgressScope(Option<DispatchProgress>);
impl Drop for ProgressScope {
    fn drop(&mut self) {
        PROGRESS.with(|p| p.replace(self.0.take()));
    }
}
impl DispatchProgress {
    pub fn verified_admission_only(&self) -> bool {
        self.0.load(Ordering::Acquire) == 1
    }
    fn enter(&self) -> ProgressScope {
        ProgressScope(PROGRESS.with(|p| p.replace(Some(self.clone()))))
    }
}
/// Transports may call this only while waiting in an admission queue with no wire action.
pub fn verified_admission_pending() {
    PROGRESS.with(|p| {
        if let Some(p) = p.borrow().as_ref() {
            let _ =
                p.0.compare_exchange(0, 1, Ordering::AcqRel, Ordering::Acquire);
        }
    });
}
/// Must precede every actual operation I/O; admission proof can never erase this state.
pub fn dispatching() {
    PROGRESS.with(|p| {
        if let Some(p) = p.borrow().as_ref() {
            p.0.store(2, Ordering::Release);
        }
    });
}
/// Install progress only during each poll, so unrelated native tasks cannot inherit it.
pub async fn with_progress<F: std::future::Future>(
    progress: DispatchProgress,
    future: F,
) -> F::Output {
    let mut future = Box::pin(future);
    std::future::poll_fn(move |cx| {
        let _scope = progress.enter();
        future.as_mut().poll(cx)
    })
    .await
}

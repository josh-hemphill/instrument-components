use super::*;
use crate::release::checked_future;
use std::future::Future;
use std::sync::atomic::AtomicU8;
use tokio::sync::Notify;

mod native;
mod worker;
pub use native::*;
pub use worker::*;

// Waker implementations are foreign code and may panic synchronously. Cleanup
// and terminal publication must survive that panic, including opaque payloads
// whose destructors could panic again. String payload destruction is known safe.
fn contain_cleanup_panic(action: impl FnOnce()) -> bool {
    match std::panic::catch_unwind(std::panic::AssertUnwindSafe(action)) {
        Ok(()) => false,
        Err(payload) => {
            discard_panic(payload);
            true
        }
    }
}
// Tokio may batch wakeups. Containing only the outer notify call can strand
// healthy waiters after one consumer panics, so contain each registered target.
struct ProtectedWake(Option<std::task::Waker>);
impl std::task::Wake for ProtectedWake {
    fn wake(self: Arc<Self>) {
        self.wake_by_ref();
    }
    fn wake_by_ref(self: &Arc<Self>) {
        let _shadow = crate::attachment::AmbientScope::shadow();
        contain_cleanup_panic(|| self.0.as_ref().unwrap().wake_by_ref());
    }
}
impl Drop for ProtectedWake {
    fn drop(&mut self) {
        let _shadow = crate::attachment::AmbientScope::shadow();
        contain_cleanup_panic(|| drop(self.0.take()));
    }
}
fn protected_waker(waker: &std::task::Waker) -> std::task::Waker {
    let _shadow = crate::attachment::AmbientScope::shadow();
    std::task::Waker::from(Arc::new(ProtectedWake(Some(waker.clone()))))
}
struct CloseRecord {
    shutdown: bool,
    started: bool,
    result: Option<Result<()>>,
}
struct Control {
    owner: invocation::Owner,
    lifecycle: AtomicU8,
    recovery: AtomicBool,
    active: AtomicBool,
    draining: AtomicBool,
    waiting: AtomicUsize,
    close: Mutex<Option<CloseRecord>>,
    changed: Notify,
    sync_changed: std::sync::Condvar,
}
impl Control {
    fn new() -> Self {
        Self {
            owner: invocation::Owner::default(),
            lifecycle: AtomicU8::new(0),
            recovery: AtomicBool::new(false),
            active: AtomicBool::new(false),
            draining: AtomicBool::new(false),
            waiting: AtomicUsize::new(0),
            close: Mutex::new(None),
            changed: Notify::new(),
            sync_changed: std::sync::Condvar::new(),
        }
    }
    fn check(&self) -> Result<()> {
        match self.lifecycle.load(Ordering::Acquire) {
            1 => Err(error(ErrorKind::SessionClosing, "close requested")),
            2 => Err(error(ErrorKind::SessionClosed, "session closed")),
            _ => Ok(()),
        }
    }
    fn request_close(&self, shutdown: bool) {
        let mut state = self.close.lock().unwrap_or_else(|p| p.into_inner());
        if state.is_none() {
            *state = Some(CloseRecord {
                shutdown,
                started: false,
                result: None,
            });
            self.lifecycle.store(1, Ordering::Release);
        }
    }
    fn begin_close_policy(&self, shutdown: bool) -> Option<bool> {
        let mut state = self.close.lock().unwrap_or_else(|p| p.into_inner());
        let record = state.get_or_insert_with(|| {
            self.lifecycle.store(1, Ordering::Release);
            CloseRecord {
                shutdown,
                started: false,
                result: None,
            }
        });
        if record.started || record.result.is_some() {
            return None;
        }
        record.started = true;
        Some(record.shutdown)
    }
    fn begin_close(&self, shutdown: bool) -> bool {
        self.begin_close_policy(shutdown).is_some()
    }
    fn finish_close(&self, result: Result<()>) {
        let mut state = self.close.lock().unwrap_or_else(|p| p.into_inner());
        let record = state.get_or_insert(CloseRecord {
            shutdown: false,
            started: true,
            result: None,
        });
        if record.result.is_none() {
            record.result = Some(result);
        }
        self.lifecycle.store(2, Ordering::Release);
        drop(state); // Waker::wake may run arbitrary code synchronously.
        self.sync_changed.notify_all();
        if contain_cleanup_panic(|| self.changed.notify_waiters()) {
            self.recovery.store(true, Ordering::Release);
        }
    }
    fn close_outcome_snapshot(&self) -> Option<Result<()>> {
        self.close
            .lock()
            .unwrap_or_else(|p| p.into_inner())
            .as_ref()
            .and_then(|r| r.result.clone())
    }
    fn wait_close_sync(&self, require_shutdown: bool) -> Result<()> {
        let mut state = self.close.lock().unwrap_or_else(|p| p.into_inner());
        loop {
            if let Some(record) = state.as_ref() {
                if let Some(result) = &record.result {
                    result.clone()?;
                    if require_shutdown && !record.shutdown {
                        return Err(error(
                            ErrorKind::Shutdown,
                            "first close did not request shutdown",
                        ));
                    }
                    return Ok(());
                }
            }
            state = self
                .sync_changed
                .wait(state)
                .unwrap_or_else(|p| p.into_inner());
        }
    }
    async fn wait_close(&self, require_shutdown: bool) -> Result<()> {
        loop {
            let changed = self.changed.notified();
            tokio::pin!(changed);
            changed.as_mut().enable();
            {
                let state = self.close.lock().unwrap_or_else(|p| p.into_inner());
                if let Some(record) = state.as_ref() {
                    if let Some(result) = &record.result {
                        result.clone()?;
                        if require_shutdown && !record.shutdown {
                            return Err(error(
                                ErrorKind::Shutdown,
                                "first close did not request shutdown",
                            ));
                        }
                        return Ok(());
                    }
                }
            }
            std::future::poll_fn(|cx| {
                let waker = protected_waker(cx.waker());
                changed
                    .as_mut()
                    .poll(&mut std::task::Context::from_waker(&waker))
            })
            .await;
        }
    }
}
fn uncertain(e: &DriverError) -> bool {
    !matches!(
        e.kind,
        ErrorKind::InvalidArgument
            | ErrorKind::UnsupportedOperation
            | ErrorKind::CancelledBeforeDispatch
    )
}
fn validate_support(
    actual: &BTreeSet<Operation>,
    envelope: &BTreeSet<Operation>,
    required: &BTreeSet<Operation>,
    mut accessor: impl FnMut(Operation) -> bool,
) -> Result<()> {
    if !actual.is_subset(envelope) || actual.iter().any(|o| !accessor(*o)) {
        return Err(error(
            ErrorKind::DriverContractViolation,
            "invalid opened capabilities",
        ));
    }
    if !required.is_subset(actual) {
        return Err(error(
            ErrorKind::UnsupportedOperation,
            "missing required capabilities",
        ));
    }
    Ok(())
}
fn request_valid(operation: Operation, channel: u32, value: Option<f64>) -> Result<()> {
    if matches!(
        operation,
        Operation::SetVoltage
            | Operation::ReadVoltage
            | Operation::OutputEnable
            | Operation::RemoteSense
    ) {
        channel_valid(channel)?;
    }
    if value
        .map(|v| !v.is_finite() || (operation == Operation::MeasureVoltageDc && v <= 0.0))
        .unwrap_or(false)
    {
        return Err(error(ErrorKind::InvalidArgument, "invalid voltage/range"));
    }
    Ok(())
}

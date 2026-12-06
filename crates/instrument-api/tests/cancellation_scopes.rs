use instrument_api::{
    cancellation::{self, CancellationFlag, Scope},
    ErrorKind,
};
use std::sync::{
    atomic::{AtomicUsize, Ordering},
    Arc,
};
#[test]
fn nested_scope_restores_parent_and_isolates_other_threads() {
    let parent = CancellationFlag::default();
    parent.cancel();
    let outer = parent.enter();
    assert_eq!(
        cancellation::check(false).unwrap_err().kind,
        ErrorKind::CancelledBeforeDispatch
    );
    {
        let _inner = Scope::enter(Arc::new(|| false));
        assert!(cancellation::check(true).is_ok());
    }
    assert_eq!(
        cancellation::check(true).unwrap_err().kind,
        ErrorKind::Cancelled
    );
    std::thread::spawn(|| assert!(cancellation::check(false).is_ok()))
        .join()
        .unwrap();
    drop(outer);
    assert!(cancellation::check(false).is_ok());
}
struct ProbeDrop(Arc<AtomicUsize>);
impl Drop for ProbeDrop {
    fn drop(&mut self) {
        assert!(cancellation::check(false).is_ok());
        self.0.fetch_add(1, Ordering::SeqCst);
    }
}
#[test]
fn probe_and_its_destructor_can_observe_cancellation_without_holding_registry_lock() {
    let dropped = Arc::new(AtomicUsize::new(0));
    let payload = ProbeDrop(dropped.clone());
    let scope = Scope::enter(Arc::new(move || {
        let _payload = &payload;
        let _nested = Scope::enter(Arc::new(|| false));
        assert!(cancellation::check(false).is_ok());
        false
    }));
    assert!(cancellation::check(false).is_ok());
    drop(scope);
    assert_eq!(dropped.load(Ordering::SeqCst), 1);
}

struct PendingDrop {
    dropped: Arc<AtomicUsize>,
}
impl std::future::Future for PendingDrop {
    type Output = ();
    fn poll(self: std::pin::Pin<&mut Self>, _: &mut std::task::Context<'_>) -> std::task::Poll<()> {
        cancellation::verified_admission_untouched();
        std::task::Poll::Pending
    }
}
impl Drop for PendingDrop {
    fn drop(&mut self) {
        cancellation::dispatching();
        self.dropped.fetch_add(1, Ordering::SeqCst);
    }
}
struct HeldProgress(Option<std::pin::Pin<Box<dyn std::future::Future<Output = ()>>>>);
impl Drop for HeldProgress {
    fn drop(&mut self) {
        drop(self.0.take());
    }
}
thread_local! { static PROGRESS_HOLDER: std::cell::RefCell<Option<HeldProgress>>=const { std::cell::RefCell::new(None) }; }
#[test]
fn progress_future_destructor_survives_thread_local_teardown_and_retains_mutation_evidence() {
    use std::future::Future;
    let dropped = Arc::new(AtomicUsize::new(0));
    let counter = dropped.clone();
    let progress = cancellation::DispatchProgress::for_backend(true);
    let observed = progress.clone();
    let retained = progress.clone();
    std::thread::spawn(move || {
        PROGRESS_HOLDER.with(|_| {}); // initialize holder before first progress poll
        let mut future = Box::pin(cancellation::with_progress(
            progress,
            PendingDrop { dropped: counter },
        ));
        assert!(future
            .as_mut()
            .poll(&mut std::task::Context::from_waker(std::task::Waker::noop()))
            .is_pending());
        assert!(observed.verified_admission_only());
        PROGRESS_HOLDER.with(|holder| *holder.borrow_mut() = Some(HeldProgress(Some(future))));
    })
    .join()
    .unwrap();
    assert_eq!(dropped.load(Ordering::SeqCst), 1);
    assert!(!retained.verified_admission_only());
}

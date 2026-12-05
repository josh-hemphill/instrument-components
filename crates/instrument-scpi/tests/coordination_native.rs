#![cfg(feature = "async")]
use instrument_api::*;
use instrument_scpi::{coordination::*, *};
use std::{
    collections::BTreeSet,
    future::Future,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
    task::Poll,
    time::Duration,
};
#[derive(Default)]
struct Signal {
    entered: AtomicBool,
    released: AtomicBool,
    changed: tokio::sync::Notify,
}
impl Signal {
    async fn block(&self) {
        self.entered.store(true, Ordering::SeqCst);
        self.changed.notify_waiters();
        loop {
            let next = self.changed.notified();
            if self.released.load(Ordering::SeqCst) {
                return;
            }
            next.await;
        }
    }
    async fn entered(&self) {
        loop {
            let next = self.changed.notified();
            if self.entered.load(Ordering::SeqCst) {
                return;
            }
            next.await;
        }
    }
    fn release(&self) {
        self.released.store(true, Ordering::SeqCst);
        self.changed.notify_waiters();
    }
}
#[derive(Default)]
struct Host {
    events: Mutex<Vec<String>>,
    signal: Signal,
    closes: std::sync::atomic::AtomicUsize,
    fail_close: std::sync::atomic::AtomicBool,
}
struct Source(Arc<Host>);
struct Io {
    host: Arc<Host>,
    name: String,
}
impl AsyncConnector for Source {
    fn open<'a>(&'a self, c: &'a OpenContext<'_>) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
        Box::pin(async move {
            Ok(Box::new(Io {
                host: self.0.clone(),
                name: c.candidate.endpoint.address.clone(),
            }) as Box<dyn AsyncMessageIo>)
        })
    }
}
impl AsyncMessageIo for Io {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            addressed_clear: true,
            ..Default::default()
        }
    }
    fn write<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move {
            self.host
                .events
                .lock()
                .unwrap()
                .push(format!("{}:{m}", self.name));
            Ok(())
        })
    }
    fn query<'a>(&'a mut self, m: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move {
            self.host
                .events
                .lock()
                .unwrap()
                .push(format!("{}:{m}", self.name));
            if self.name == "alpha" {
                self.host.signal.block().await;
            }
            Ok("1".into())
        })
    }
    fn device_clear(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            self.host
                .events
                .lock()
                .unwrap()
                .push(format!("{}:SDC", self.name));
            Ok(())
        })
    }
    fn close(&mut self) -> Result<()> {
        self.host
            .closes
            .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
        if self
            .host
            .fail_close
            .swap(false, std::sync::atomic::Ordering::SeqCst)
        {
            Err(DriverError::new(
                ErrorKind::Transport,
                "injected native close failure",
            ))
        } else {
            Ok(())
        }
    }
}
fn key() -> BusKey {
    BusKey {
        provider: "async-test".into(),
        board: 0,
    }
}
fn binding(name: &str, primary: u8) -> BusBinding {
    BusBinding {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: name.into(),
        },
        bus: key(),
        device: DeviceAddress {
            primary,
            secondary: None,
        },
    }
}
fn setup() -> (BusCoordinator, Arc<Host>, CoordinatedAsyncConnector) {
    let c = BusCoordinator::default();
    c.register_bus(key(), None).unwrap();
    let h = Arc::new(Host::default());
    let source = CoordinatedAsyncConnector::new(
        Arc::new(Source(h.clone())),
        c.clone(),
        vec![
            binding("alpha", 1),
            binding("beta", 2),
            binding("gamma", 3),
            binding("alias", 1),
        ],
    )
    .unwrap();
    (c, h, source)
}
async fn open(source: &CoordinatedAsyncConnector, name: &str) -> Box<dyn AsyncMessageIo> {
    let candidate = Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: name.into(),
        },
        identity: Identity::default(),
    };
    source
        .open(&OpenContext {
            candidate: &candidate,
            ownership: ConnectionOwnership::Owned,
            required: &BTreeSet::new(),
        })
        .await
        .unwrap()
}
async fn wait(c: &BusCoordinator, predicate: impl Fn(BusSnapshot) -> bool) {
    tokio::time::timeout(Duration::from_secs(5), async {
        while !predicate(c.snapshot(&key()).unwrap()) {
            tokio::task::yield_now().await;
        }
    })
    .await
    .unwrap();
}
#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn detached_lease_release_defers_ownership_until_native_transfer_drains() {
    let (c, h, source) = setup();
    let mut alpha = open(&source, "alpha").await;
    let mut beta = open(&source, "beta").await;
    let lease = alpha.begin_transaction(false).await.unwrap().unwrap();
    let context = lease.context();
    let mut pending = Box::pin(in_context(context, alpha.query("blocked")));
    std::future::poll_fn(|cx| {
        assert!(pending.as_mut().poll(cx).is_pending());
        Poll::Ready(())
    })
    .await;
    h.signal.entered().await;
    drop(lease);
    assert!(c.snapshot(&key()).unwrap().active);
    let next = tokio::spawn(async move {
        let mut lease = beta.begin_transaction(false).await?.unwrap();
        let context = lease.context();
        in_context(context, async {
            beta.write("next").await?;
            lease.complete()?;
            Ok::<_, DriverError>(())
        })
        .await
    });
    wait(&c, |s| s.pending == 1).await;
    assert!(!h.events.lock().unwrap().iter().any(|e| e == "beta:next"));
    h.signal.release();
    assert_eq!(
        pending.as_mut().await.unwrap_err().kind,
        ErrorKind::SessionClosing
    );
    drop(pending);
    next.await.unwrap().unwrap();
    assert!(c
        .needs_recovery(
            &key(),
            DeviceAddress {
                primary: 1,
                secondary: None
            }
        )
        .unwrap());
    alpha.close().unwrap();
}
#[tokio::test]
async fn cancelled_unpolled_waiter_cannot_block_new_generation() {
    let (c, _h, source) = setup();
    let mut alpha = open(&source, "alpha").await;
    let mut beta = open(&source, "beta").await;
    let mut gamma = open(&source, "gamma").await;
    let lease = alpha.begin_transaction(false).await.unwrap().unwrap();
    let mut stale = beta.begin_transaction(false);
    std::future::poll_fn(|cx| {
        assert!(stale.as_mut().poll(cx).is_pending());
        Poll::Ready(())
    })
    .await;
    assert_eq!(c.snapshot(&key()).unwrap().pending, 1);
    c.cancel_bus(&key()).unwrap();
    assert_eq!(c.snapshot(&key()).unwrap().pending, 0);
    drop(lease);
    let mut next = tokio::time::timeout(Duration::from_secs(1), gamma.begin_transaction(false))
        .await
        .unwrap()
        .unwrap()
        .unwrap();
    next.complete().unwrap();
    drop(next);
    assert!(matches!(stale.await,Err(e) if e.kind==ErrorKind::CancelledBeforeDispatch));
}
#[tokio::test]
async fn native_drop_quarantines_active_device_and_purges_queued_future() {
    let (c, h, source) = setup();
    let mut alpha = open(&source, "alpha").await;
    let mut beta = open(&source, "beta").await;
    let lease = alpha.begin_transaction(false).await.unwrap().unwrap();
    let context = lease.context();
    let mut native = Box::pin(in_context(context, alpha.query("blocked")));
    std::future::poll_fn(|cx| {
        assert!(native.as_mut().poll(cx).is_pending());
        Poll::Ready(())
    })
    .await;
    h.signal.entered().await;
    let mut queued = beta.begin_transaction(false);
    std::future::poll_fn(|cx| {
        assert!(queued.as_mut().poll(cx).is_pending());
        Poll::Ready(())
    })
    .await;
    drop(queued);
    assert_eq!(c.snapshot(&key()).unwrap().pending, 0);
    drop(native);
    drop(lease);
    assert!(!c.snapshot(&key()).unwrap().active);
    assert!(c
        .needs_recovery(
            &key(),
            DeviceAddress {
                primary: 1,
                secondary: None
            }
        )
        .unwrap());
}
#[tokio::test]
async fn settle_wakes_on_bus_cancel_without_a_native_job() {
    for started in [false, true] {
        let (c, _h, source) = setup();
        let mut beta = open(&source, "beta").await;
        let mut lease = beta.begin_transaction(false).await.unwrap().unwrap();
        if started {
            in_context(lease.context(), beta.write("started"))
                .await
                .unwrap();
        }
        let mut settle = lease.settle_async(Duration::from_secs(60));
        std::future::poll_fn(|cx| {
            assert!(settle.as_mut().poll(cx).is_pending());
            Poll::Ready(())
        })
        .await;
        c.cancel_bus(&key()).unwrap();
        assert_eq!(
            tokio::time::timeout(Duration::from_secs(1), settle)
                .await
                .unwrap()
                .unwrap_err()
                .kind,
            if started {
                ErrorKind::Cancelled
            } else {
                ErrorKind::CancelledBeforeDispatch
            }
        );
        drop(lease);
        assert!(!c.snapshot(&key()).unwrap().active);
        assert_eq!(
            c.needs_recovery(
                &key(),
                DeviceAddress {
                    primary: 2,
                    secondary: None
                }
            )
            .unwrap(),
            started
        );
    }
}

#[tokio::test]
async fn native_close_failure_retires_once_and_reopen_requires_addressed_recovery() {
    let (c, h, source) = setup();
    h.fail_close.store(true, Ordering::SeqCst);
    let mut first = open(&source, "alpha").await;
    assert_eq!(first.close().unwrap_err().kind, ErrorKind::Transport);
    first.close().unwrap();
    assert_eq!(h.closes.load(Ordering::SeqCst), 1);
    let mut alias = open(&source, "alias").await;
    assert_eq!(
        alias.begin_transaction(false).await.err().unwrap().kind,
        ErrorKind::SessionNeedsRecovery
    );
    let mut lease = alias.begin_transaction(true).await.unwrap().unwrap();
    in_context(lease.context(), async {
        alias.device_clear().await.unwrap();
        lease.complete().unwrap();
    })
    .await;
    drop(lease);
    assert!(!c
        .needs_recovery(
            &key(),
            DeviceAddress {
                primary: 1,
                secondary: None
            }
        )
        .unwrap());
    alias.close().unwrap();
    assert_eq!(h.closes.load(Ordering::SeqCst), 2);
}
#[tokio::test]
async fn native_cancellation_after_response_or_sdc_before_commit_never_removes_quarantine() {
    let (c, _h, source) = setup();
    let mut beta = open(&source, "beta").await;
    let mut lease = beta.begin_transaction(false).await.unwrap().unwrap();
    in_context(lease.context(), async {
        assert_eq!(beta.query("complete-response").await.unwrap(), "1");
    })
    .await;
    c.cancel_bus(&key()).unwrap();
    assert_eq!(lease.complete().unwrap_err().kind, ErrorKind::Cancelled);
    drop(lease);
    let address = DeviceAddress {
        primary: 2,
        secondary: None,
    };
    assert!(c.needs_recovery(&key(), address).unwrap());
    let mut recovery = beta.begin_transaction(true).await.unwrap().unwrap();
    in_context(recovery.context(), beta.device_clear())
        .await
        .unwrap();
    c.cancel_bus(&key()).unwrap();
    assert_eq!(recovery.complete().unwrap_err().kind, ErrorKind::Cancelled);
    drop(recovery);
    assert!(c.needs_recovery(&key(), address).unwrap());
    let mut recovery = beta.begin_transaction(true).await.unwrap().unwrap();
    in_context(recovery.context(), beta.device_clear())
        .await
        .unwrap();
    recovery.complete().unwrap();
    drop(recovery);
    assert!(!c.needs_recovery(&key(), address).unwrap());
}

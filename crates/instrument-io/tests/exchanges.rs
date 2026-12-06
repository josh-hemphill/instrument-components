use instrument_api::cancellation::CancellationFlag;
use instrument_io::*;
use std::{
    collections::VecDeque,
    sync::{
        atomic::{AtomicUsize, Ordering},
        Arc, Mutex,
    },
    time::Duration,
};
const OPTIONS: LineOptions = LineOptions {
    maximum_request_bytes: 128,
    maximum_reply_bytes: 512,
    one_reply_per_request: true,
};
#[derive(Default)]
struct Transcript {
    sent: Vec<u8>,
    reads: usize,
    writes: usize,
    closes: usize,
}
struct Port {
    transcript: Arc<Mutex<Transcript>>,
    reply: VecDeque<u8>,
    response: Vec<u8>,
    maximum_write: usize,
    fail_write: Option<usize>,
    fail_close: bool,
    unknown_buffer: bool,
    #[cfg(feature = "async")]
    pending_write: bool,
    #[cfg(feature = "async")]
    pending_read: bool,
    #[cfg(feature = "async")]
    cancel_read: bool,
    #[cfg(feature = "async")]
    accesses: Arc<AtomicUsize>,
}
impl Port {
    fn new(response: &[u8]) -> Self {
        Self {
            transcript: Arc::new(Mutex::new(Transcript::default())),
            reply: VecDeque::new(),
            response: response.to_vec(),
            maximum_write: usize::MAX,
            fail_write: None,
            fail_close: false,
            unknown_buffer: false,
            #[cfg(feature = "async")]
            pending_write: false,
            #[cfg(feature = "async")]
            pending_read: false,
            #[cfg(feature = "async")]
            cancel_read: false,
            #[cfg(feature = "async")]
            accesses: Arc::new(AtomicUsize::new(0)),
        }
    }
}
impl BoundedBytePort for Port {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        Ok(if self.unknown_buffer {
            None
        } else {
            Some(self.reply.len())
        })
    }
    fn write(&mut self, bytes: &[u8], remaining: Duration) -> PortResult<usize> {
        assert!(!remaining.is_zero());
        let mut journal = self.transcript.lock().unwrap();
        journal.writes += 1;
        if self.fail_write == Some(journal.writes) {
            return Err(PortError {
                kind: PortErrorKind::Transport,
                message: "uncertain write".into(),
            });
        }
        let count = bytes.len().min(self.maximum_write);
        journal.sent.extend_from_slice(&bytes[..count]);
        if bytes[..count].contains(&10) {
            self.reply.extend(&self.response);
        }
        Ok(count)
    }
    fn read(&mut self, bytes: &mut [u8], remaining: Duration) -> PortResult<usize> {
        assert!(!remaining.is_zero());
        self.transcript.lock().unwrap().reads += 1;
        if let Some(byte) = self.reply.pop_front() {
            bytes[0] = byte;
            Ok(1)
        } else {
            Ok(0)
        }
    }
    fn close(&mut self) -> PortResult<()> {
        self.transcript.lock().unwrap().closes += 1;
        if self.fail_close {
            Err(PortError {
                kind: PortErrorKind::Transport,
                message: "release unproven".into(),
            })
        } else {
            Ok(())
        }
    }
}
#[test]
fn fragmented_frames_partial_suffixes_and_payload_bounds() {
    for response in [b"READY\n".as_slice(), b"READY\r\n".as_slice()] {
        let mut port = Port::new(response);
        port.maximum_write = 2;
        let journal = port.transcript.clone();
        let mut session = LineSession::owned(port, OPTIONS).unwrap();
        assert_eq!(
            session
                .exchange(
                    "STATUS?",
                    Duration::from_secs(1),
                    &CancellationFlag::default()
                )
                .unwrap(),
            "READY"
        );
        assert_eq!(journal.lock().unwrap().sent, b"STATUS?\n");
        assert_eq!(journal.lock().unwrap().writes, 4);
        session.join_close().unwrap();
        session.join_close().unwrap();
        assert_eq!(journal.lock().unwrap().closes, 1);
    }
    let response = [vec![b'A'; 512], b"\r\n".to_vec()].concat();
    let mut session = LineSession::owned(Port::new(&response), OPTIONS).unwrap();
    assert_eq!(
        session
            .exchange(
                "READ?",
                Duration::from_secs(1),
                &CancellationFlag::default()
            )
            .unwrap()
            .len(),
        512
    );
}
#[test]
fn stale_surplus_malformed_and_overflow_frames_never_feed_another_request() {
    for response in [
        b"OK\nOLD\n".to_vec(),
        b"BAD\rX\n".to_vec(),
        b"BAD\x01\n".to_vec(),
        [vec![b'A'; 513], vec![10]].concat(),
    ] {
        let port = Port::new(&response);
        let journal = port.transcript.clone();
        let mut session = LineSession::owned(port, OPTIONS).unwrap();
        assert_eq!(
            session
                .exchange(
                    "READ?",
                    Duration::from_secs(1),
                    &CancellationFlag::default()
                )
                .unwrap_err()
                .code,
            LineErrorCode::Framing
        );
        let writes = journal.lock().unwrap().writes;
        assert_eq!(
            session
                .exchange(
                    "NEXT?",
                    Duration::from_secs(1),
                    &CancellationFlag::default()
                )
                .unwrap_err()
                .code,
            LineErrorCode::SessionQuarantined
        );
        assert_eq!(journal.lock().unwrap().writes, writes);
    }
    let mut port = Port::new(b"OK\n");
    port.reply.extend(b"STALE\n");
    let journal = port.transcript.clone();
    let mut session = LineSession::owned(port, OPTIONS).unwrap();
    assert_eq!(
        session
            .exchange("NEW?", Duration::from_secs(1), &CancellationFlag::default())
            .unwrap_err()
            .code,
        LineErrorCode::Framing
    );
    assert_eq!(journal.lock().unwrap().writes, 0);
}
#[test]
fn cancellation_unknown_buffer_partial_failure_and_failed_close_are_distinct() {
    let caller = CancellationFlag::default();
    caller.cancel();
    let mut port = Port::new(b"OK\n");
    port.maximum_write = 2;
    port.fail_write = Some(2);
    port.fail_close = true;
    let journal = port.transcript.clone();
    let mut session = LineSession::owned(port, OPTIONS).unwrap();
    let control = session.control();
    assert_eq!(
        session
            .exchange("READ?", Duration::from_secs(1), &caller)
            .unwrap_err()
            .code,
        LineErrorCode::CancelledBeforeDispatch
    );
    assert!(!control.status().quarantined);
    let error = session
        .exchange(
            "READ?",
            Duration::from_secs(1),
            &CancellationFlag::default(),
        )
        .unwrap_err();
    assert_eq!(error.code, LineErrorCode::Transport);
    assert!(error.dispatch_attempted);
    assert_eq!(journal.lock().unwrap().sent, b"RE");
    assert!(session.join_close().is_err());
    assert!(session.join_close().is_err());
    assert!(!control.status().closed);
    assert_eq!(journal.lock().unwrap().closes, 1);
    let mut port = Port::new(b"OK\n");
    port.unknown_buffer = true;
    let journal = port.transcript.clone();
    let mut session = LineSession::owned(port, OPTIONS).unwrap();
    assert_eq!(
        session
            .exchange(
                "READ?",
                Duration::from_secs(1),
                &CancellationFlag::default()
            )
            .unwrap_err()
            .code,
        LineErrorCode::UnsupportedPort
    );
    assert_eq!(journal.lock().unwrap().writes, 0);
}
#[test]
fn borrowed_resource_remains_open_after_session_close_and_drop() {
    let mut port = Port::new(b"OK\n");
    let journal = port.transcript.clone();
    {
        let mut session = LineSession::owned(BorrowedPort::new(&mut port), OPTIONS).unwrap();
        assert_eq!(
            session
                .exchange("PING", Duration::from_secs(1), &CancellationFlag::default())
                .unwrap(),
            "OK"
        );
        session.join_close().unwrap();
    }
    assert_eq!(journal.lock().unwrap().closes, 0);
    BoundedBytePort::close(&mut port).unwrap();
}

#[test]
fn invalid_owned_constructor_closes_consumed_port_and_retains_cleanup_error() {
    let mut port = Port::new(b"OK\n");
    port.fail_close = true;
    let journal = port.transcript.clone();
    let error = match LineSession::owned(
        port,
        LineOptions {
            one_reply_per_request: false,
            ..OPTIONS
        },
    ) {
        Err(error) => error,
        Ok(_) => panic!("must refuse"),
    };
    assert_eq!(error.code, LineErrorCode::InvalidInput);
    assert!(error.provider_error.is_some());
    assert_eq!(journal.lock().unwrap().closes, 1);
}
struct PanickingPort(Arc<AtomicUsize>);
impl BoundedBytePort for PanickingPort {
    fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
        Ok(Some(0))
    }
    fn write(&mut self, _: &[u8], _: Duration) -> PortResult<usize> {
        unreachable!()
    }
    fn read(&mut self, _: &mut [u8], _: Duration) -> PortResult<usize> {
        unreachable!()
    }
    fn close(&mut self) -> PortResult<()> {
        self.0.fetch_add(1, Ordering::SeqCst);
        panic!("close panic")
    }
}
impl Drop for PanickingPort {
    fn drop(&mut self) {
        panic!("destructor panic")
    }
}
#[test]
fn owned_close_and_destruction_unwind_independently_before_receipt() {
    let closes = Arc::new(AtomicUsize::new(0));
    let mut session = LineSession::owned(PanickingPort(closes.clone()), OPTIONS).unwrap();
    let control = session.control();
    let error = session.join_close().unwrap_err();
    assert!(error.message.contains("close panicked"));
    assert!(error.message.contains("destruction panicked"));
    assert!(!control.status().closed);
    assert_eq!(control.status().close_result, Some(Err(error)));
    drop(session);
    assert_eq!(closes.load(Ordering::SeqCst), 1);
}
struct RegressingClock(AtomicUsize);
impl MonotonicClock for RegressingClock {
    fn now(&self) -> Duration {
        let index = self.0.fetch_add(1, Ordering::SeqCst).min(3);
        Duration::from_millis([0, 100, 200, 50][index])
    }
}
#[test]
fn clock_regression_within_exchange_window_cannot_expand_budget() {
    let port = Port::new(b"OK\n");
    let journal = port.transcript.clone();
    let mut session = LineSession::with_clock(
        port,
        OPTIONS,
        Arc::new(RegressingClock(AtomicUsize::new(0))),
    )
    .unwrap();
    assert_eq!(
        session
            .exchange(
                "READ?",
                Duration::from_secs(1),
                &CancellationFlag::default()
            )
            .unwrap_err()
            .code,
        LineErrorCode::ProviderContractViolation
    );
    assert!(session.control().status().quarantined);
    assert_eq!(journal.lock().unwrap().reads, 0);
}
struct Clock {
    calls: AtomicUsize,
    close_at: usize,
    control: Mutex<Option<LineControl>>,
}
impl MonotonicClock for Clock {
    fn now(&self) -> Duration {
        if self.calls.fetch_add(1, Ordering::SeqCst) + 1 == self.close_at {
            self.control
                .lock()
                .unwrap()
                .as_ref()
                .unwrap()
                .request_close();
        }
        Duration::ZERO
    }
}
#[test]
fn close_winning_immediately_before_first_write_refuses_dispatch() {
    let clock = Arc::new(Clock {
        calls: AtomicUsize::new(0),
        close_at: 3,
        control: Mutex::new(None),
    });
    let port = Port::new(b"OK\n");
    let journal = port.transcript.clone();
    let mut session = LineSession::with_clock(port, OPTIONS, clock.clone()).unwrap();
    *clock.control.lock().unwrap() = Some(session.control());
    let error = session
        .exchange(
            "READ?",
            Duration::from_secs(1),
            &CancellationFlag::default(),
        )
        .unwrap_err();
    assert_eq!(error.code, LineErrorCode::CancelledBeforeDispatch);
    assert!(!error.dispatch_attempted);
    assert_eq!(journal.lock().unwrap().writes, 0);
}
#[cfg(feature = "async")]
mod native {
    use super::*;
    use std::{
        future::Future,
        pin::Pin,
        task::{Context, Poll, Waker},
    };
    struct Access(Arc<AtomicUsize>);
    impl Access {
        fn new(count: Arc<AtomicUsize>) -> Self {
            count.fetch_add(1, Ordering::SeqCst);
            Self(count)
        }
    }
    impl Drop for Access {
        fn drop(&mut self) {
            self.0.fetch_sub(1, Ordering::SeqCst);
        }
    }
    impl AsyncBoundedBytePort for Port {
        fn buffered_byte_count(&self) -> PortResult<Option<usize>> {
            BoundedBytePort::buffered_byte_count(self)
        }
        fn write<'a>(
            &'a mut self,
            bytes: &'a [u8],
            remaining: Duration,
            _stop: PortStop,
        ) -> PortFuture<'a, usize> {
            Box::pin(async move {
                let _access = Access::new(self.accesses.clone());
                if self.pending_write {
                    std::future::pending::<()>().await;
                }
                BoundedBytePort::write(self, bytes, remaining)
            })
        }
        fn read<'a>(
            &'a mut self,
            bytes: &'a mut [u8],
            remaining: Duration,
            stop: PortStop,
        ) -> PortFuture<'a, usize> {
            Box::pin(async move {
                let _access = Access::new(self.accesses.clone());
                if self.cancel_read {
                    return std::future::poll_fn(|_| {
                        if stop.is_cancelled() {
                            Poll::Ready(Err(PortError {
                                kind: PortErrorKind::Cancelled,
                                message: "provider stopped".into(),
                            }))
                        } else {
                            Poll::Pending
                        }
                    })
                    .await;
                }
                if self.pending_read {
                    std::future::pending::<()>().await;
                }
                BoundedBytePort::read(self, bytes, remaining)
            })
        }
        fn close(&mut self) -> PortResult<()> {
            assert_eq!(self.accesses.load(Ordering::SeqCst), 0);
            BoundedBytePort::close(self)
        }
    }
    fn poll<T>(future: Pin<&mut impl Future<Output = T>>) -> Poll<T> {
        future.poll(&mut Context::from_waker(Waker::noop()))
    }
    #[test]
    fn native_drop_retains_fence_after_inflight_write_or_read_and_drains_host_access() {
        for write in [true, false] {
            let mut port = Port::new(b"OK\n");
            port.pending_write = write;
            port.pending_read = !write;
            let accesses = port.accesses.clone();
            let journal = port.transcript.clone();
            let mut session = AsyncLineSession::owned(port, OPTIONS).unwrap();
            let control = session.control();
            let caller = CancellationFlag::default();
            let mut future = Box::pin(session.exchange("READ?", Duration::from_secs(1), &caller));
            assert!(poll(future.as_mut()).is_pending());
            assert_eq!(accesses.load(Ordering::SeqCst), 1);
            control.request_close();
            assert!(!control.status().closed);
            assert!(control.status().active);
            assert_eq!(journal.lock().unwrap().closes, 0);
            drop(future);
            assert_eq!(accesses.load(Ordering::SeqCst), 0);
            assert!(!control.status().active);
            assert!(control.status().quarantined);
            session.join_close().unwrap();
            assert!(control.status().closed);
            assert_eq!(journal.lock().unwrap().closes, 1);
        }
    }
    #[test]
    fn cooperative_stop_retains_typed_cancellation_and_actual_terminal() {
        let mut port = Port::new(b"OK\n");
        port.cancel_read = true;
        let accesses = port.accesses.clone();
        let mut session = AsyncLineSession::owned(port, OPTIONS).unwrap();
        let caller = CancellationFlag::default();
        let mut future = Box::pin(session.exchange("READ?", Duration::from_secs(1), &caller));
        assert!(poll(future.as_mut()).is_pending());
        caller.cancel();
        let error = match poll(future.as_mut()) {
            Poll::Ready(Err(error)) => error,
            _ => panic!("stopped provider must finish"),
        };
        assert_eq!(error.code, LineErrorCode::Cancelled);
        assert!(error.dispatch_attempted);
        drop(future);
        assert_eq!(accesses.load(Ordering::SeqCst), 0);
        session.join_close().unwrap();
    }
    #[test]
    fn forgotten_future_never_certifies_terminal_or_releases_active_port() {
        let mut port = Port::new(b"OK\n");
        port.pending_read = true;
        let accesses = port.accesses.clone();
        let journal = port.transcript.clone();
        let mut session = AsyncLineSession::owned(port, OPTIONS).unwrap();
        let control = session.control();
        let caller = CancellationFlag::default();
        let mut future = Box::pin(session.exchange("READ?", Duration::from_secs(1), &caller));
        assert!(poll(future.as_mut()).is_pending());
        std::mem::forget(future);
        assert!(session.join_close().is_err());
        assert!(!control.status().closed);
        assert!(control.status().close_result.is_none());
        assert_eq!(journal.lock().unwrap().closes, 0);
        assert_eq!(accesses.load(Ordering::SeqCst), 1);
        drop(session);
        assert!(control.status().active);
        assert!(control.status().quarantined);
        assert!(!control.status().closed);
        assert_eq!(journal.lock().unwrap().closes, 0); // deliberately retained; lost future has no terminal proof
    }
    #[test]
    fn native_unpolled_drop_is_untouched_and_complete_frames_match_sync() {
        let port = Port::new(b"OK\r\n");
        let journal = port.transcript.clone();
        let mut session = AsyncLineSession::owned(port, OPTIONS).unwrap();
        let caller = CancellationFlag::default();
        drop(session.exchange("READ?", Duration::from_secs(1), &caller));
        assert_eq!(journal.lock().unwrap().writes, 0);
        assert!(!session.control().status().quarantined);
        let mut future = Box::pin(session.exchange("READ?", Duration::from_secs(1), &caller));
        assert_eq!(poll(future.as_mut()), Poll::Ready(Ok("OK".into())));
        drop(future);
        assert!(!session.control().status().active);
    }
}

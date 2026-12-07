//! Development-only strict scripts. Production SDK packages never depend on TestKit.
use instrument_api::*;
use instrument_scpi::*;
use std::{
    collections::{BTreeMap, VecDeque},
    sync::{Arc, Mutex},
    thread::ThreadId,
};
#[derive(Debug, Clone)]
pub enum ScriptStep {
    Write(String),
    WriteFailure(String, DriverError),
    Query(String, Result<String>),
    QueryBytes(String, usize, Result<Vec<u8>>),
    Status(Result<u8>),
    DeviceClear(Result<()>),
    Recover(Result<()>),
    Close(Result<()>),
}
#[derive(Debug, Default)]
struct State {
    remaining: VecDeque<ScriptStep>,
    events: Vec<String>,
    threads: Vec<ThreadId>,
    opens: usize,
    closes: usize,
    violations: usize,
    active: usize,
    attempts: usize,
    checkpoints: BTreeMap<usize, ScriptCheckpoint>,
}
#[derive(Debug, Clone)]
pub struct Script {
    state: Arc<Mutex<State>>,
    capabilities: MessageCapabilities,
}
impl Script {
    pub fn new(steps: impl IntoIterator<Item = ScriptStep>) -> Self {
        Self {
            capabilities: MessageCapabilities::default(),
            state: Arc::new(Mutex::new(State {
                remaining: steps.into_iter().collect(),
                ..State::default()
            })),
        }
    }
    pub fn with_capabilities(mut self, capabilities: MessageCapabilities) -> Self {
        self.capabilities = capabilities;
        self
    }
    /// Attach a checkpoint to a zero-based message/close step before the first open.
    /// Open itself is not a script step. Clones share the same finite fixture.
    pub fn with_checkpoint(self, index: usize, checkpoint: ScriptCheckpoint) -> Result<Self> {
        {
            let mut state = self.state.lock().unwrap();
            if state.opens != 0
                || state.attempts != 0
                || index >= state.remaining.len()
                || state.checkpoints.contains_key(&index)
            {
                return Err(contract(
                    "checkpoint index is invalid, duplicated or attached after open",
                ));
            }
            state.checkpoints.insert(index, checkpoint);
        }
        Ok(self)
    }
    fn prepare(&self, kind: &str, message: &str, max: Option<usize>) -> Result<Prepared> {
        let mut state = self.state.lock().unwrap();
        state.threads.push(std::thread::current().id());
        state.events.push(if let Some(bound) = max {
            format!("raw:{message}:{bound}")
        } else if kind == "status" {
            "status".into()
        } else {
            format!("{kind}:{message}")
        });
        if kind == "close" {
            state.closes += 1;
        }
        let index = state.attempts;
        state.attempts += 1;
        let checkpoint = state.checkpoints.remove(&index);
        let step = state.remaining.pop_front();
        let matches = match (kind, &step) {
            (
                "write",
                Some(ScriptStep::Write(expected) | ScriptStep::WriteFailure(expected, _)),
            ) => message == expected,
            ("query", Some(ScriptStep::Query(expected, _))) => message == expected,
            ("raw", Some(ScriptStep::QueryBytes(expected, bound, _))) => {
                message == expected && max == Some(*bound)
            }
            ("status", Some(ScriptStep::Status(_)))
            | ("clear", Some(ScriptStep::DeviceClear(_)))
            | ("recover", Some(ScriptStep::Recover(_)))
            | ("close", Some(ScriptStep::Close(_))) => true,
            _ => false,
        };
        if !matches {
            state.violations += 1;
            return Err(contract(format!("unexpected {kind}: {message}")));
        }
        state.active += 1;
        Ok(Prepared {
            script: self.clone(),
            step,
            checkpoint,
            terminal: false,
        })
    }
    fn bytes(&self, message: &str, max: usize) -> Result<Vec<u8>> {
        match self.prepare("raw", message, Some(max))?.run()? {
            Reply::Bytes(bytes) => Ok(bytes),
            _ => unreachable!(),
        }
    }
    fn status(&self) -> Result<u8> {
        match self.prepare("status", "", None)?.run()? {
            Reply::Status(value) => Ok(value),
            _ => unreachable!(),
        }
    }
    pub fn events(&self) -> Vec<String> {
        self.state.lock().unwrap().events.clone()
    }
    pub fn opens(&self) -> usize {
        self.state.lock().unwrap().opens
    }
    pub fn closes(&self) -> usize {
        self.state.lock().unwrap().closes
    }
    pub fn assert_complete(&self) -> Result<()> {
        let complete = {
            let state = self.state.lock().unwrap();
            state.remaining.is_empty() && state.violations == 0 && state.active == 0
        };
        if complete {
            Ok(())
        } else {
            Err(DriverError::new(
                ErrorKind::DriverContractViolation,
                "unconsumed script steps",
            ))
        }
    }
    pub fn assert_thread_affinity(&self) -> Result<()> {
        let state = self.state.lock().unwrap();
        if state
            .threads
            .iter()
            .all(|t| Some(t) == state.threads.first())
            && !state.threads.is_empty()
        {
            Ok(())
        } else {
            Err(DriverError::new(
                ErrorKind::DriverContractViolation,
                "SDK thread affinity violated",
            ))
        }
    }
    fn record_open(&self) {
        let mut state = self.state.lock().unwrap();
        state.opens += 1;
        state.threads.push(std::thread::current().id());
    }
    fn call(&self, kind: &str, message: &str) -> Result<String> {
        match self.prepare(kind, message, None)?.run()? {
            Reply::Text(text) => Ok(text),
            _ => unreachable!(),
        }
    }
    #[cfg(feature = "async")]
    async fn call_async(&self, kind: &str, message: &str) -> Result<String> {
        yield_once().await;
        match self.prepare(kind, message, None)?.run_async().await? {
            Reply::Text(text) => Ok(text),
            _ => unreachable!(),
        }
    }
}

fn contract(message: impl Into<String>) -> DriverError {
    DriverError::new(ErrorKind::DriverContractViolation, message)
}

/// Finite synthetic-provider checkpoint. Observation does not release or stop it.
#[derive(Debug, Clone)]
pub struct ScriptCheckpoint {
    inner: Arc<CheckpointState>,
    timeout: std::time::Duration,
    observe_cancellation: bool,
}
#[derive(Debug, Default)]
struct CheckpointState {
    entered: std::sync::atomic::AtomicBool,
    released: std::sync::atomic::AtomicBool,
}
impl Default for ScriptCheckpoint {
    fn default() -> Self {
        Self {
            inner: Arc::new(CheckpointState::default()),
            timeout: std::time::Duration::from_secs(5),
            observe_cancellation: true,
        }
    }
}
impl ScriptCheckpoint {
    pub fn new(timeout: std::time::Duration) -> Result<Self> {
        if timeout.is_zero() || timeout > std::time::Duration::from_secs(10) {
            return Err(DriverError::new(
                ErrorKind::InvalidArgument,
                "checkpoint timeout must be finite in (0,10s]",
            ));
        }
        Ok(Self {
            timeout,
            ..Self::default()
        })
    }
    /// Model a bounded provider that must drain even after controlling stop.
    pub fn with_cancellation_observation(mut self, observe: bool) -> Self {
        self.observe_cancellation = observe;
        self
    }
    pub fn entered(&self) -> bool {
        self.inner
            .entered
            .load(std::sync::atomic::Ordering::Acquire)
    }
    pub fn release(&self) {
        self.inner
            .released
            .store(true, std::sync::atomic::Ordering::Release);
    }
    fn begin(&self) -> std::time::Instant {
        self.inner
            .entered
            .store(true, std::sync::atomic::Ordering::Release);
        std::time::Instant::now()
    }
    fn waiting(&self, start: std::time::Instant) -> Result<bool> {
        if self.observe_cancellation {
            instrument_api::cancellation::check(true)?;
        }
        if start.elapsed() >= self.timeout {
            return Err(contract(
                "test checkpoint expired without release; fixture failure, not instrument timeout",
            ));
        }
        Ok(!self
            .inner
            .released
            .load(std::sync::atomic::Ordering::Acquire))
    }
    fn wait(&self) -> Result<()> {
        let start = self.begin();
        while self.waiting(start)? {
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
        Ok(())
    }
    #[cfg(feature = "async")]
    async fn wait_async(&self) -> Result<()> {
        let start = self.begin();
        while self.waiting(start)? {
            // Runtime/timer absence is an explicit fixture error, never a blocking native bridge.
            let timer = std::panic::catch_unwind(|| {
                tokio::time::sleep(std::time::Duration::from_millis(2))
            })
            .map_err(|payload| {
                if !payload.is::<String>() && !payload.is::<&'static str>() {
                    std::mem::forget(payload);
                }
                contract("async checkpoint requires an enabled Tokio timer")
            })?;
            timer.await;
        }
        Ok(())
    }
}
enum Reply {
    Text(String),
    Bytes(Vec<u8>),
    Status(u8),
}
struct Prepared {
    script: Script,
    step: Option<ScriptStep>,
    checkpoint: Option<ScriptCheckpoint>,
    terminal: bool,
}
impl Prepared {
    fn finish(&mut self, wait: Result<()>) -> Result<Reply> {
        self.terminal = true;
        if let Err(error) = wait {
            if error.kind == ErrorKind::DriverContractViolation {
                self.script.state.lock().unwrap().violations += 1;
            }
            return Err(error);
        }
        match self.step.take().expect("prepared script owns one step") {
            ScriptStep::Write(_) => Ok(Reply::Text(String::new())),
            ScriptStep::WriteFailure(_, error) => Err(error),
            ScriptStep::Query(_, result) => result.map(Reply::Text),
            ScriptStep::QueryBytes(_, bound, result) => {
                let bytes = result?;
                if bytes.len() > bound {
                    return Err(DriverError::new(
                        ErrorKind::Parse,
                        "script raw response oversized",
                    ));
                }
                Ok(Reply::Bytes(bytes))
            }
            ScriptStep::Status(result) => result.map(Reply::Status),
            ScriptStep::DeviceClear(result)
            | ScriptStep::Recover(result)
            | ScriptStep::Close(result) => result.map(|()| Reply::Text(String::new())),
        }
    }
    fn run(mut self) -> Result<Reply> {
        let wait = self
            .checkpoint
            .as_ref()
            .map_or(Ok(()), ScriptCheckpoint::wait);
        self.finish(wait)
    }
    #[cfg(feature = "async")]
    async fn run_async(mut self) -> Result<Reply> {
        let wait = if let Some(checkpoint) = &self.checkpoint {
            checkpoint.wait_async().await
        } else {
            Ok(())
        };
        self.finish(wait)
    }
}
impl Drop for Prepared {
    fn drop(&mut self) {
        let mut state = self.script.state.lock().unwrap();
        state.active -= 1;
        if !self.terminal {
            state.violations += 1;
        }
    }
}

struct ScriptIo(Script);
impl MessageIo for ScriptIo {
    fn capabilities(&self) -> MessageCapabilities {
        self.0.capabilities
    }
    fn query_bounded(&mut self, m: &str, max: usize) -> Result<String> {
        if max == 0 || max > self.0.capabilities.max_body_bytes {
            return Err(DriverError::new(ErrorKind::InvalidArgument, "script bound"));
        }
        let b = self.0.call("query", m)?;
        if b.len() > max {
            return Err(DriverError::new(
                ErrorKind::Parse,
                "script text response oversized",
            ));
        }
        Ok(b)
    }
    fn query_bytes(&mut self, m: &str, max: usize) -> Result<Vec<u8>> {
        self.0.bytes(m, max)
    }
    fn read_status_byte(&mut self, left: std::time::Duration) -> Result<u8> {
        if left.is_zero() {
            return Err(DriverError::new(ErrorKind::Timeout, "zero poll deadline"));
        }
        self.0.status()
    }
    fn device_clear(&mut self) -> Result<()> {
        self.0.call("clear", "").map(|_| ())
    }

    fn write(&mut self, message: &str) -> Result<()> {
        self.0.call("write", message).map(|_| ())
    }
    fn query(&mut self, message: &str) -> Result<String> {
        self.0.call("query", message)
    }
    fn recover(&mut self) -> Result<()> {
        self.0.call("recover", "").map(|_| ())
    }
    fn close(&mut self) -> Result<()> {
        self.0.call("close", "").map(|_| ())
    }
}
impl Connector for Script {
    fn open(&self, _context: &OpenContext<'_>) -> Result<Box<dyn MessageIo>> {
        self.record_open();
        Ok(Box::new(ScriptIo(self.clone())))
    }
}
#[cfg(feature = "async")]
async fn yield_once() {
    let mut yielded = false;
    std::future::poll_fn(move |cx| {
        if yielded {
            std::task::Poll::Ready(())
        } else {
            yielded = true;
            cx.waker().wake_by_ref();
            std::task::Poll::Pending
        }
    })
    .await
}
#[cfg(feature = "async")]
impl AsyncMessageIo for ScriptIo {
    fn capabilities(&self) -> MessageCapabilities {
        self.0.capabilities
    }
    fn query_bounded<'a>(&'a mut self, m: &'a str, max: usize) -> DriverFuture<'a, String> {
        Box::pin(async move {
            if max == 0 || max > self.0.capabilities.max_body_bytes {
                return Err(DriverError::new(ErrorKind::InvalidArgument, "script bound"));
            }
            let body = self.0.call_async("query", m).await?;
            if body.len() > max {
                return Err(DriverError::new(
                    ErrorKind::Parse,
                    "script text response oversized",
                ));
            }
            Ok(body)
        })
    }
    fn query_bytes<'a>(&'a mut self, m: &'a str, max: usize) -> DriverFuture<'a, Vec<u8>> {
        Box::pin(async move {
            yield_once().await;
            match self.0.prepare("raw", m, Some(max))?.run_async().await? {
                Reply::Bytes(bytes) => Ok(bytes),
                _ => unreachable!(),
            }
        })
    }
    fn read_status_byte(&mut self, left: std::time::Duration) -> DriverFuture<'_, u8> {
        Box::pin(async move {
            if left.is_zero() {
                return Err(DriverError::new(ErrorKind::Timeout, "zero poll deadline"));
            }
            yield_once().await;
            match self.0.prepare("status", "", None)?.run_async().await? {
                Reply::Status(value) => Ok(value),
                _ => unreachable!(),
            }
        })
    }
    fn device_clear(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move { self.0.call_async("clear", "").await.map(|_| ()) })
    }
    fn write<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move { self.0.call_async("write", message).await.map(|_| ()) })
    }
    fn query<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move { self.0.call_async("query", message).await })
    }
    fn recover(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move { self.0.call_async("recover", "").await.map(|_| ()) })
    }
    fn close(&mut self) -> Result<()> {
        self.0.call("close", "").map(|_| ())
    }
}
#[cfg(feature = "async")]
impl AsyncConnector for Script {
    fn open<'a>(
        &'a self,
        _context: &'a OpenContext<'_>,
    ) -> DriverFuture<'a, Box<dyn AsyncMessageIo>> {
        Box::pin(async move {
            self.record_open();
            Ok(Box::new(ScriptIo(self.clone())) as Box<dyn AsyncMessageIo>)
        })
    }
}

#[derive(Debug, Clone)]
pub struct CatalogCase {
    pub id: &'static str,
    pub calls: Vec<instrument_api::catalog::CatalogRequest>,
    pub script: Vec<ScriptStep>,
    pub expected: Option<instrument_api::catalog::CatalogReply>,
    pub expected_error: Option<ErrorKind>,
}

#[cfg(test)]
mod checkpoint_tests {
    use super::*;
    use std::time::{Duration, Instant};

    fn entered(checkpoint: &ScriptCheckpoint) {
        let start = Instant::now();
        while !checkpoint.entered() {
            assert!(start.elapsed() < Duration::from_secs(3));
            std::thread::yield_now();
        }
    }
    #[test]
    fn sync_checkpoint_keeps_completion_pending_without_holding_metadata() {
        let checkpoint = ScriptCheckpoint::default();
        let script = Script::new([ScriptStep::Query("Q?".into(), Ok("1".into()))])
            .with_checkpoint(0, checkpoint.clone())
            .unwrap();
        let fixture = script.clone();
        let worker = std::thread::spawn(move || MessageIo::query(&mut ScriptIo(fixture), "Q?"));
        entered(&checkpoint);
        assert_eq!(script.events(), vec!["query:Q?"]);
        assert!(script.assert_complete().is_err());
        assert!(!worker.is_finished());
        checkpoint.release();
        assert_eq!(worker.join().unwrap().unwrap(), "1");
        script.assert_complete().unwrap();
    }
    #[test]
    fn noncooperative_checkpoint_retains_actual_sync_attempt_until_release() {
        let checkpoint = ScriptCheckpoint::default().with_cancellation_observation(false);
        let script = Script::new([ScriptStep::Query("Q?".into(), Ok("1".into()))])
            .with_checkpoint(0, checkpoint.clone())
            .unwrap();
        let fixture = script.clone();
        let stop = instrument_api::cancellation::CancellationFlag::default();
        let actor_stop = stop.clone();
        let worker = std::thread::spawn(move || {
            let _scope = actor_stop.enter();
            MessageIo::query(&mut ScriptIo(fixture), "Q?")
        });
        entered(&checkpoint);
        stop.cancel();
        assert!(!worker.is_finished());
        assert!(script.assert_complete().is_err());
        checkpoint.release();
        assert_eq!(worker.join().unwrap().unwrap(), "1");
        script.assert_complete().unwrap();
    }
    #[test]
    fn missing_release_is_fixture_contract_failure() {
        let checkpoint = ScriptCheckpoint::new(Duration::from_millis(5)).unwrap();
        let script = Script::new([ScriptStep::Status(Ok(1))])
            .with_checkpoint(0, checkpoint)
            .unwrap();
        let error =
            MessageIo::read_status_byte(&mut ScriptIo(script.clone()), Duration::from_secs(1))
                .unwrap_err();
        assert_eq!(error.kind, ErrorKind::DriverContractViolation);
        assert!(script.assert_complete().is_err());
    }
    #[test]
    fn attachment_requires_valid_unique_preopen_index() {
        let script = Script::new([ScriptStep::Close(Ok(()))]);
        assert!(script
            .clone()
            .with_checkpoint(1, ScriptCheckpoint::default())
            .is_err());
        script
            .clone()
            .with_checkpoint(0, ScriptCheckpoint::default())
            .unwrap();
        assert!(script
            .clone()
            .with_checkpoint(0, ScriptCheckpoint::default())
            .is_err());
        script.record_open();
        assert!(script
            .with_checkpoint(0, ScriptCheckpoint::default())
            .is_err());
    }
    #[cfg(feature = "async")]
    #[tokio::test(flavor = "current_thread")]
    async fn native_checkpoint_yields_and_actual_release_completes() {
        let checkpoint = ScriptCheckpoint::default();
        let script = Script::new([ScriptStep::Query("Q?".into(), Ok("1".into()))])
            .with_checkpoint(0, checkpoint.clone())
            .unwrap();
        let fixture = script.clone();
        let operation =
            tokio::spawn(async move { AsyncMessageIo::query(&mut ScriptIo(fixture), "Q?").await });
        tokio::time::timeout(Duration::from_secs(3), async {
            while !checkpoint.entered() {
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap();
        assert!(!operation.is_finished());
        assert!(script.assert_complete().is_err());
        assert_eq!(script.events(), vec!["query:Q?"]);
        checkpoint.release();
        assert_eq!(operation.await.unwrap().unwrap(), "1");
        script.assert_complete().unwrap();
    }
    #[cfg(feature = "async")]
    #[tokio::test(flavor = "current_thread")]
    async fn dropping_native_attempt_never_promotes_an_abandoned_fixture_to_complete() {
        let checkpoint = ScriptCheckpoint::default();
        let script = Script::new([ScriptStep::Query("Q?".into(), Ok("1".into()))])
            .with_checkpoint(0, checkpoint.clone())
            .unwrap();
        let fixture = script.clone();
        let operation =
            tokio::spawn(async move { AsyncMessageIo::query(&mut ScriptIo(fixture), "Q?").await });
        tokio::time::timeout(Duration::from_secs(3), async {
            while !checkpoint.entered() {
                tokio::task::yield_now().await;
            }
        })
        .await
        .unwrap();
        operation.abort();
        assert!(operation.await.unwrap_err().is_cancelled());
        checkpoint.release();
        assert!(script.assert_complete().is_err());
    }
}

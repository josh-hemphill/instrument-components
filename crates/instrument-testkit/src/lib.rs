//! Development-only strict scripts. Production SDK packages never depend on TestKit.
use instrument_api::*;
use instrument_scpi::*;
use std::{
    collections::VecDeque,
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
    fn bytes(&self, message: &str, max: usize) -> Result<Vec<u8>> {
        let mut s = self.state.lock().unwrap();
        s.threads.push(std::thread::current().id());
        s.events.push(format!("raw:{message}:{max}"));
        match s.remaining.pop_front() {
            Some(ScriptStep::QueryBytes(expected, bound, reply))
                if expected == message && bound == max =>
            {
                let b = reply?;
                if b.len() > max {
                    return Err(DriverError::new(
                        ErrorKind::Parse,
                        "script raw response oversized",
                    ));
                }
                Ok(b)
            }
            _ => {
                s.violations += 1;
                Err(DriverError::new(
                    ErrorKind::DriverContractViolation,
                    "unexpected raw message/bound",
                ))
            }
        }
    }
    fn status(&self) -> Result<u8> {
        let mut s = self.state.lock().unwrap();
        s.events.push("status".into());
        s.threads.push(std::thread::current().id());
        match s.remaining.pop_front() {
            Some(ScriptStep::Status(v)) => v,
            _ => {
                s.violations += 1;
                Err(DriverError::new(
                    ErrorKind::DriverContractViolation,
                    "unexpected status poll",
                ))
            }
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
            state.remaining.is_empty() && state.violations == 0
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
        let mut state = self.state.lock().unwrap();
        state.threads.push(std::thread::current().id());
        state.events.push(format!("{kind}:{message}"));
        if kind == "close" {
            state.closes += 1;
        }
        let next = state.remaining.pop_front();
        match (kind, next) {
            ("write", Some(ScriptStep::Write(expected))) if message == expected => {
                Ok(String::new())
            }
            ("write", Some(ScriptStep::WriteFailure(expected, failure))) if message == expected => {
                Err(failure)
            }
            ("query", Some(ScriptStep::Query(expected, reply))) if message == expected => reply,
            ("clear", Some(ScriptStep::DeviceClear(result)))
            | ("recover", Some(ScriptStep::Recover(result)))
            | ("close", Some(ScriptStep::Close(result))) => result.map(|_| String::new()),
            _ => {
                state.violations += 1;
                Err(DriverError::new(
                    ErrorKind::DriverContractViolation,
                    format!("unexpected {kind}: {message}"),
                ))
            }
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
            let result = MessageIo::query_bounded(self, m, max);
            yield_once().await;
            result
        })
    }
    fn query_bytes<'a>(&'a mut self, m: &'a str, max: usize) -> DriverFuture<'a, Vec<u8>> {
        Box::pin(async move {
            let result = self.0.bytes(m, max);
            yield_once().await;
            result
        })
    }
    fn read_status_byte(&mut self, left: std::time::Duration) -> DriverFuture<'_, u8> {
        Box::pin(async move {
            let result = MessageIo::read_status_byte(self, left);
            yield_once().await;
            result
        })
    }
    fn device_clear(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            let result = self.0.call("clear", "").map(|_| ());
            yield_once().await;
            result
        })
    }

    fn write<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, ()> {
        Box::pin(async move {
            let result = self.0.call("write", message).map(|_| ());
            yield_once().await;
            result
        })
    }
    fn query<'a>(&'a mut self, message: &'a str) -> DriverFuture<'a, String> {
        Box::pin(async move {
            let result = self.0.call("query", message);
            yield_once().await;
            result
        })
    }
    fn recover(&mut self) -> DriverFuture<'_, ()> {
        Box::pin(async move {
            let result = self.0.call("recover", "").map(|_| ());
            yield_once().await;
            result
        })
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

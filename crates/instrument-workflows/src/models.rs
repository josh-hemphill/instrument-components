use instrument_api::{
    cancellation::CancellationFlag,
    catalog::{CatalogOperation, CatalogRequest, Quantity},
    ConnectionOwnership, DriverError, Endpoint, ErrorKind, ExecutionMode,
};
use std::{
    sync::{Arc, OnceLock},
    time::{Duration, Instant},
};

pub const MAX_OBSERVATIONS: usize = 1_000_000;
pub const MAX_CHANNELS: usize = 16;
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WorkflowErrorCode {
    Driver,
    Busy,
    Reserved,
    Closing,
    Quarantined,
    InvalidOwner,
    UnsupportedLifecycle,
    InvalidPlan,
    Deadline,
    Incomplete,
    PermissionRequired,
    MetadataMismatch,
    PrerequisiteRevoked,
}
#[derive(Debug, Clone)]
pub struct WorkflowError {
    pub code: WorkflowErrorCode,
    pub message: String,
    pub driver: Option<DriverError>,
    /// Host stop evidence captured when the primary failure was first observed.
    pub caller_stop_at_failure: Option<bool>,
    /// A separate controlling-wait error; it never replaces an actual provider failure.
    pub observation_failure: Option<DriverError>,
}
impl WorkflowError {
    pub fn new(code: WorkflowErrorCode, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
            driver: None,
            caller_stop_at_failure: None,
            observation_failure: None,
        }
    }
    pub(crate) fn with_caller_stop(mut self, requested: bool) -> Self {
        self.caller_stop_at_failure = Some(requested);
        self
    }
    #[cfg(feature = "async")]
    pub(crate) fn record_observation_failure(&mut self, failure: DriverError) {
        match &mut self.observation_failure {
            Some(previous) => previous.message.push_str(&format!("; {failure}")),
            None => self.observation_failure = Some(failure),
        }
    }
    /// SDK generated views retain their DriverError return type. Inherent
    /// workflow methods preserve the structured workflow code and original cause.
    pub fn into_driver(self) -> DriverError {
        let observation = self.observation_failure;
        let mut primary = self.driver.unwrap_or_else(|| {
            DriverError::new(
                match self.code {
                    WorkflowErrorCode::Closing => ErrorKind::SessionClosing,
                    WorkflowErrorCode::Quarantined => ErrorKind::SessionNeedsRecovery,
                    WorkflowErrorCode::Deadline => ErrorKind::Timeout,
                    WorkflowErrorCode::UnsupportedLifecycle => ErrorKind::UnsupportedOperation,
                    _ => ErrorKind::InvalidArgument,
                },
                format!("workflow::{:?}: {}", self.code, self.message),
            )
        });
        if let Some(observation) = observation {
            primary
                .message
                .push_str(&format!("; host observation: {observation}"));
        }
        primary
    }
}
impl From<DriverError> for WorkflowError {
    fn from(driver: DriverError) -> Self {
        Self {
            code: WorkflowErrorCode::Driver,
            message: driver.message.clone(),
            driver: Some(driver),
            caller_stop_at_failure: None,
            observation_failure: None,
        }
    }
}
impl std::fmt::Display for WorkflowError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "{:?}: {}", self.code, self.message)?;
        if let Some(observation) = &self.observation_failure {
            write!(f, "; host observation: {observation}")?;
        }
        Ok(())
    }
}
impl std::error::Error for WorkflowError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        self.driver.as_ref().map(|cause| cause as _)
    }
}
pub type WorkflowResult<T> = std::result::Result<T, WorkflowError>;
pub type WorkflowFuture<'a, T> =
    std::pin::Pin<Box<dyn std::future::Future<Output = WorkflowResult<T>> + Send + 'a>>;

/// Combined host-delay cancellation. Clocks call check periodically; Sync delays
/// include captured ambient SDK stop authority, async delays use the explicit flag.
#[derive(Clone)]
pub struct WorkflowCancellation {
    explicit: CancellationFlag,
    ambient: Option<instrument_api::cancellation::CancellationSnapshot>,
}
impl WorkflowCancellation {
    pub(crate) fn sync(explicit: CancellationFlag) -> Self {
        Self {
            explicit,
            ambient: Some(instrument_api::cancellation::capture()),
        }
    }
    pub fn explicit(explicit: CancellationFlag) -> Self {
        Self {
            explicit,
            ambient: None,
        }
    }
    pub fn check(&self) -> WorkflowResult<()> {
        let ambient =
            crate::budget::host_call(|| self.ambient.as_ref().is_some_and(|a| a.is_cancelled()))?;
        if self.explicit.is_cancelled() || ambient {
            Err(WorkflowError::from(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "host delay stopped",
            ))
            .with_caller_stop(true))
        } else {
            Ok(())
        }
    }
}
/// Pure monotonic host time and delay. No provider, transaction, or board lease
/// may be owned by delay. Implementations must be thread safe; workers may read time.
pub trait WorkflowClock: Send + Sync {
    fn now(&self) -> Duration;
    fn delay(&self, duration: Duration, stop: &WorkflowCancellation) -> WorkflowResult<()>;
    #[cfg(feature = "async")]
    fn delay_async<'a>(
        &'a self,
        duration: Duration,
        stop: WorkflowCancellation,
    ) -> WorkflowFuture<'a, ()>;
}
#[derive(Default)]
pub struct MonotonicWorkflowClock;
impl MonotonicWorkflowClock {
    pub fn new() -> Self {
        Self
    }
    fn stopped(stop: &WorkflowCancellation) -> WorkflowResult<()> {
        stop.check()
    }
}
impl WorkflowClock for MonotonicWorkflowClock {
    fn now(&self) -> Duration {
        static ORIGIN: OnceLock<Instant> = OnceLock::new();
        ORIGIN.get_or_init(Instant::now).elapsed()
    }
    fn delay(&self, duration: Duration, stop: &WorkflowCancellation) -> WorkflowResult<()> {
        let origin = Instant::now();
        loop {
            Self::stopped(stop)?;
            let elapsed = origin.elapsed();
            if elapsed >= duration {
                return Ok(());
            }
            std::thread::sleep((duration - elapsed).min(Duration::from_millis(2)));
        }
    }
    #[cfg(feature = "async")]
    fn delay_async<'a>(
        &'a self,
        duration: Duration,
        stop: WorkflowCancellation,
    ) -> WorkflowFuture<'a, ()> {
        Box::pin(async move {
            let origin = Instant::now();
            loop {
                Self::stopped(&stop)?;
                let elapsed = origin.elapsed();
                if elapsed >= duration {
                    return Ok(());
                }
                // Default async delays require a Tokio runtime with time enabled.
                let timer = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    tokio::time::sleep((duration - elapsed).min(Duration::from_millis(2)))
                }))
                .map_err(|payload| {
                    if !payload.is::<String>() && !payload.is::<&'static str>() {
                        std::mem::forget(payload);
                    }
                    WorkflowError::from(DriverError::new(
                        ErrorKind::UnsupportedExecutionMode,
                        "async host delay requires a Tokio runtime with time enabled",
                    ))
                })?;
                timer.await;
            }
        })
    }
}
#[derive(Clone)]
pub struct WorkflowOptions {
    timeout: Duration,
    cleanup_timeout: Duration,
    clock: Arc<dyn WorkflowClock>,
    forward_origin: Option<Duration>,
}
impl WorkflowOptions {
    /// Use an earlier start coordinate from this same clock for all forward work.
    /// Future coordinates refuse when sampled; cleanup always gets a fresh origin.
    pub fn with_forward_origin(mut self, origin: Duration) -> Self {
        self.forward_origin = Some(origin);
        self
    }
    pub fn forward_origin(&self) -> Option<Duration> {
        self.forward_origin
    }

    pub fn new(timeout: Duration) -> WorkflowResult<Self> {
        Self::with_clock(
            timeout,
            Duration::from_secs(5),
            Arc::new(MonotonicWorkflowClock),
        )
    }
    pub fn with_clock(
        timeout: Duration,
        cleanup_timeout: Duration,
        clock: Arc<dyn WorkflowClock>,
    ) -> WorkflowResult<Self> {
        if timeout.is_zero()
            || timeout > Duration::from_secs(86400)
            || cleanup_timeout.is_zero()
            || cleanup_timeout > Duration::from_secs(600)
        {
            return Err(WorkflowError::new(
                WorkflowErrorCode::InvalidPlan,
                "workflow timeout must be in (0,24h], cleanup timeout in (0,600s]",
            ));
        }
        Ok(Self {
            timeout,
            cleanup_timeout,
            clock,
            forward_origin: None,
        })
    }
    pub fn timeout(&self) -> Duration {
        self.timeout
    }
    pub fn cleanup_timeout(&self) -> Duration {
        self.cleanup_timeout
    }
    pub fn clock(&self) -> &Arc<dyn WorkflowClock> {
        &self.clock
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BackendOwnership {
    None,
    PollingActive,
    ScopePending,
    ScopeComplete,
    SweepPending,
    SweepComplete,
    SweepConsumed,
    Unknown,
    Closed,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ClientHealth {
    Idle,
    Reserved,
    Active,
    Quarantined,
    Closing,
    Closed,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum DispatchDisposition {
    NeverDispatched,
    Completed,
    UncertainAfterDispatch,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum WorkflowTermination {
    Complete,
    Cancelled,
    Deadline,
    Failed,
}
/// Identity of a private client generation, not global endpoint exclusivity.
#[derive(Debug, Clone)]
pub struct BindingContext {
    pub client_id: u64,
    pub driver_id: String,
    pub endpoint: Endpoint,
    pub mode: ExecutionMode,
    pub ownership: ConnectionOwnership,
}
/// Host/backend facts; backend admission never proves wire traffic.
#[derive(Debug, Clone)]
pub struct DispatchReceipt {
    pub operation: CatalogOperation,
    pub disposition: DispatchDisposition,
    pub value_validated: bool,
    pub provider_terminal: bool,
    pub runtime_recovery_required: Option<bool>,
    pub caller_cancellation: bool,
    pub runtime_generation: Option<u64>,
    pub job_id: Option<u64>,
    pub runtime_admission_attempted: Option<bool>,
    pub backend_started: Option<bool>,
    pub driver_reported_cancelled_before_dispatch: Option<bool>,
    pub deadline_before_dispatch: bool,
    pub actual_request: Option<CatalogRequest>,
}
#[derive(Debug, Clone)]
pub struct ClientSnapshot {
    pub binding: BindingContext,
    pub health: ClientHealth,
    pub backend: BackendOwnership,
    /// Logical frontend call, including result acceptance. Not provider/board ownership.
    pub call_active: bool,
    pub last_dispatch: Option<DispatchReceipt>,
}
#[derive(Debug, Clone)]
pub struct Observation {
    pub value: Quantity,
    pub host_start: Duration,
    pub host_end: Duration,
    pub dispatch: DispatchReceipt,
}
#[derive(Debug, Clone)]
pub struct ObservationSeries {
    pub unit: instrument_api::catalog::Unit,
    pub observations: Vec<Observation>,
}

/// Actual resource release and observed SDK close outcome are separate facts.
/// A caller that drops its close waiter can join later to observe protocol errors.
#[derive(Debug, Clone)]
pub struct ClientCloseReceipt {
    pub binding: BindingContext,
    pub requested: bool,
    pub require_shutdown: Option<bool>,
    pub observed_close_terminal: bool,
    pub close_failure: Option<DriverError>,
    pub resource: instrument_runtime::ResourceReleaseSnapshot,
}

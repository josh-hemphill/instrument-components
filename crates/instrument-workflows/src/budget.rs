use crate::state::err;
use crate::*;
use instrument_api::{
    cancellation::CancellationFlag, catalog::CatalogRequest, DriverError, ErrorKind,
};
use std::{
    sync::{Arc, Mutex, OnceLock},
    time::Duration,
};
pub(crate) fn host_call<T>(f: impl FnOnce() -> T) -> WorkflowResult<T> {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)).map_err(|payload| {
        // Unknown panic payloads can themselves have arbitrary panicking Drop.
        if !payload.is::<String>() && !payload.is::<&'static str>() {
            std::mem::forget(payload);
        }
        WorkflowError::from(DriverError::new(
            ErrorKind::DriverContractViolation,
            "workflow host callback or future panicked",
        ))
    })
}
pub(crate) struct Budget {
    pub options: WorkflowOptions,
    pub origin: Duration,
    pub limit: Duration,
    last: Mutex<Duration>,
    scope_deadline: OnceLock<Duration>,
    followup_limit: OnceLock<Duration>,
}
impl Budget {
    pub fn new(options: WorkflowOptions, cleanup: bool) -> WorkflowResult<Arc<Self>> {
        let sampled = host_call(|| options.clock().now())?;
        let origin = if cleanup {
            sampled
        } else {
            options.forward_origin().unwrap_or(sampled)
        };
        if origin > sampled {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "Forward origin must not be in the future",
            ));
        }
        let limit = if cleanup {
            options.cleanup_timeout()
        } else {
            options.timeout()
        };
        Ok(Arc::new(Self {
            options,
            origin,
            limit,
            last: Mutex::new(sampled),
            scope_deadline: OnceLock::new(),
            followup_limit: OnceLock::new(),
        }))
    }
    pub fn observe(&self) -> WorkflowResult<Duration> {
        let now = host_call(|| self.options.clock().now())?;
        let mut last = self.last.lock().unwrap_or_else(|p| p.into_inner());
        if now < *last {
            return Err(err(
                WorkflowErrorCode::InvalidPlan,
                "monotonic workflow clock regressed",
            ));
        }
        *last = now;
        Ok(now)
    }
    pub fn elapsed(&self) -> WorkflowResult<Duration> {
        Ok(self.observe()? - self.origin)
    }
    /// The bounded recipe owns this budget exclusively and opens one poll window.
    pub fn begin_scope_window(&self, window: Duration) -> WorkflowResult<Duration> {
        // Single can consume most of the outer budget. Apply the interval
        // margin to the earlier deadline, including at final admission.
        let deadline = self.elapsed()?.saturating_add(window).min(self.limit);
        self.scope_deadline.set(deadline).map_err(|_| {
            err(
                WorkflowErrorCode::InvalidPlan,
                "scope window already started",
            )
        })?;
        Ok(deadline)
    }
    // The initial poll may start anywhere before the window closes. Later
    // admissions need a full interval left, including equality to one tick.
    pub fn require_poll_interval(&self, deadline: Duration, interval: Duration) {
        self.followup_limit
            .get_or_init(|| deadline - interval + Duration::from_nanos(1));
    }
    // Manual polls and every verified abort use the original workflow budget.
    pub fn scope_limit(&self, request: &CatalogRequest) -> Option<Duration> {
        match request {
            CatalogRequest::OscilloscopePollSingle => Some(
                self.followup_limit
                    .get()
                    .or_else(|| self.scope_deadline.get())
                    .copied()
                    .unwrap_or(self.limit)
                    .min(self.limit),
            ),
            CatalogRequest::OscilloscopeAbortAcquisition => Some(self.limit),
            _ => None,
        }
    }
    pub fn sampled_elapsed(&self) -> Duration {
        *self.last.lock().unwrap_or_else(|p| p.into_inner()) - self.origin
    }
    pub fn check_scope_reply(&self) -> WorkflowResult<()> {
        if self
            .scope_deadline
            .get()
            .is_some_and(|&deadline| self.sampled_elapsed() > deadline)
        {
            return Err(err(
                WorkflowErrorCode::Deadline,
                "scope status arrived after the poll window",
            ));
        }
        Ok(())
    }
    pub fn remaining(&self) -> WorkflowResult<Duration> {
        self.limit
            .checked_sub(self.elapsed()?)
            .filter(|v| !v.is_zero())
            .ok_or_else(|| {
                err(
                    WorkflowErrorCode::Deadline,
                    "workflow deadline expired; admitted provider work may overrun",
                )
            })
    }
    pub fn check(&self, stop: &CancellationFlag) -> WorkflowResult<()> {
        self.stop(stop)?;
        self.remaining()?;
        self.stop(stop)
    }
    pub fn check_admission(
        &self,
        request: &CatalogRequest,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        self.check(stop)?;
        if self
            .scope_limit(request)
            .is_some_and(|end| self.sampled_elapsed() >= end)
        {
            return Err(err(
                WorkflowErrorCode::Deadline,
                "scope operation expired before runtime admission",
            ));
        }
        Ok(())
    }
    pub fn check_after_dispatch(&self, stop: &CancellationFlag) -> WorkflowResult<()> {
        self.check(stop).map_err(|mut failure| {
            if let Some(driver) = &mut failure.driver {
                if driver.kind == ErrorKind::CancelledBeforeDispatch {
                    driver.kind = ErrorKind::Cancelled;
                }
            }
            failure
        })
    }
    fn stop(&self, stop: &CancellationFlag) -> WorkflowResult<()> {
        if stop.is_cancelled() {
            Err(WorkflowError::from(DriverError::new(
                ErrorKind::CancelledBeforeDispatch,
                "workflow caller stopped",
            ))
            .with_caller_stop(true))
        } else {
            Ok(())
        }
    }
    pub fn delay(&self, duration: Duration, stop: &CancellationFlag) -> WorkflowResult<()> {
        self.check(stop)?;
        let duration = duration.min(self.remaining()?);
        host_call(|| {
            self.options
                .clock()
                .delay(duration, &crate::WorkflowCancellation::sync(stop.clone()))
        })??;
        self.check(stop)
    }
    #[cfg(feature = "async")]
    pub async fn delay_async(
        &self,
        duration: Duration,
        stop: &CancellationFlag,
    ) -> WorkflowResult<()> {
        self.check(stop)?;
        let duration = duration.min(self.remaining()?);
        let future = host_call(|| {
            self.options.clock().delay_async(
                duration,
                crate::WorkflowCancellation::explicit(stop.clone()),
            )
        })?;
        crate::clients::contain_future(future).await?;
        self.check(stop)
    }
    pub fn deadline(
        self: &Arc<Self>,
        request: &CatalogRequest,
    ) -> WorkflowResult<instrument_runtime::InvocationDeadline> {
        let last = *self.last.lock().unwrap_or_else(|p| p.into_inner());
        Ok(instrument_runtime::InvocationDeadline::new(
            self.clone(),
            self.origin,
            self.scope_limit(request).unwrap_or(self.limit),
            last,
        )?)
    }
    pub fn readiness(&self, request: CatalogRequest) -> WorkflowResult<CatalogRequest> {
        let seconds = match &request {
            CatalogRequest::SpectrumAnalyzerReadSweepComplete { timeout_seconds } => {
                timeout_seconds.unwrap_or(600.0)
            }
            CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds } => *seconds,
            _ => return Ok(request),
        };
        let requested = instrument_runtime::whole_readiness_milliseconds(seconds)?;
        let milliseconds = self
            .remaining()?
            .as_millis()
            .min(requested as u128)
            .min(600000);
        if milliseconds == 0 {
            return Err(err(
                WorkflowErrorCode::Deadline,
                "less than one whole millisecond remains; readiness not dispatched",
            ));
        }
        let actual = milliseconds as f64 / 1000.0;
        Ok(match request {
            CatalogRequest::SpectrumAnalyzerReadSweepComplete { .. } => {
                CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                    timeout_seconds: Some(actual),
                }
            }
            CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { .. } => {
                CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: actual }
            }
            _ => unreachable!(),
        })
    }
}
impl instrument_runtime::InvocationClock for Budget {
    fn now(&self) -> instrument_api::Result<Duration> {
        self.observe().map_err(WorkflowError::into_driver)
    }
}

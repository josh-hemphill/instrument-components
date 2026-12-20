use crate::*;
use instrument_api::catalog::CatalogRequest;
use std::time::Duration;
/// Pure monotonic host time. Actors may sample this on their dedicated thread.
/// Implementations must be thread safe and must not perform I/O.
pub trait InvocationClock: Send + Sync {
    fn now(&self) -> Result<Duration>;
}
/// Pure metadata gate checked after an actor clock sample. The actor may check
/// before capability lookup and again before dispatch. No I/O, user waits,
/// provider access or callbacks under another lock. False refuses admission.
pub trait InvocationAdmission: Send + Sync {
    fn allow(&self) -> bool;
}
/// Single-use backend-admission deadline. Queue time counts. Admitted provider
/// work still drains, and the deadline cannot interrupt physical I/O.
pub struct InvocationDeadline {
    clock: Option<Arc<dyn InvocationClock>>,
    origin: Duration,
    duration: Duration,
    last: Duration,
    admission: Option<Arc<dyn InvocationAdmission>>,
}
pub(crate) struct DeadlineDecision {
    pub request: Result<CatalogRequest>,
    pub expired: bool,
    pub denied: bool,
}
impl InvocationDeadline {
    pub fn new(
        clock: Arc<dyn InvocationClock>,
        origin: Duration,
        duration: Duration,
        last_observed: Duration,
    ) -> Result<Self> {
        if duration.is_zero() || duration > Duration::from_secs(86400) || last_observed < origin {
            return Err(error(
                ErrorKind::InvalidArgument,
                "invalid invocation deadline",
            ));
        }
        Ok(Self {
            clock: Some(clock),
            origin,
            duration,
            last: last_observed,
            admission: None,
        })
    }
    pub fn with_admission(mut self, admission: Arc<dyn InvocationAdmission>) -> Self {
        self.admission = Some(admission);
        self
    }
    // Both methods call this after capability lookup. Distinguish a local stop
    // from a CancelledBeforeDispatch reported by the provider itself.
    pub(crate) fn scope_refusal(
        &mut self,
        request: &CatalogRequest,
    ) -> Result<Option<ScopeDispatch>> {
        let decision = self.finish_preparing(request.clone());
        if decision.expired {
            debug_assert!(!decision.denied);
            return Ok(Some(ScopeDispatch::Expired));
        }
        decision.request?;
        match instrument_api::cancellation::check(false) {
            Ok(()) => Ok(None),
            Err(e) if e.kind == ErrorKind::CancelledBeforeDispatch => {
                Ok(Some(ScopeDispatch::Cancelled(e)))
            }
            Err(e) => Err(e),
        }
    }

    #[cfg(feature = "async")]
    pub(crate) fn prepare(&mut self, request: CatalogRequest) -> DeadlineDecision {
        self.evaluate(request, false)
    }

    pub(crate) fn finish_preparing(&mut self, request: CatalogRequest) -> DeadlineDecision {
        self.evaluate(request, true)
    }

    fn evaluate(
        &mut self,
        mut request: CatalogRequest,
        check_metadata_before_clock: bool,
    ) -> DeadlineDecision {
        if check_metadata_before_clock {
            if let Some(refusal) = self.refusal() {
                return refusal;
            }
        }
        let clock = self
            .clock
            .as_ref()
            .expect("only a live deadline can be sampled");
        let now = match catch_provider_panic(|| clock.now(), "admission clock panicked") {
            Ok(Ok(now)) => now,
            Ok(Err(failure)) => {
                return DeadlineDecision {
                    request: Err(failure),
                    expired: false,
                    denied: false,
                }
            }
            Err(failure) => {
                return DeadlineDecision {
                    request: Err(failure),
                    expired: false,
                    denied: false,
                }
            }
        };
        if now < self.last {
            return DeadlineDecision {
                request: Err(error(
                    ErrorKind::DriverContractViolation,
                    "admission clock regressed",
                )),
                expired: false,
                denied: false,
            };
        }
        self.last = now;
        let elapsed = now - self.origin;
        let Some(remaining) = self.duration.checked_sub(elapsed).filter(|v| !v.is_zero()) else {
            return Self::expired();
        };
        let requested_seconds = match &request {
            CatalogRequest::SpectrumAnalyzerReadSweepComplete { timeout_seconds } => {
                Some(timeout_seconds.unwrap_or(600.0))
            }
            CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds } => Some(*seconds),
            _ => None,
        };
        if let Some(seconds) = requested_seconds {
            let requested = match crate::whole_readiness_milliseconds(seconds) {
                Ok(value) => value,
                Err(failure) => {
                    return DeadlineDecision {
                        request: Err(failure),
                        expired: false,
                        denied: false,
                    }
                }
            };
            let milliseconds = remaining.as_millis().min(requested as u128).min(600000);
            if milliseconds == 0 {
                return Self::expired();
            }
            let actual = milliseconds as f64 / 1000.0;
            request = match request {
                CatalogRequest::SpectrumAnalyzerReadSweepComplete { .. } => {
                    CatalogRequest::SpectrumAnalyzerReadSweepComplete {
                        timeout_seconds: Some(actual),
                    }
                }
                CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { .. } => {
                    CatalogRequest::SpectrumAnalyzerWaitOpcWithTimeout { seconds: actual }
                }
                _ => unreachable!(),
            };
        }
        if !check_metadata_before_clock {
            if let Some(refusal) = self.refusal() {
                return refusal;
            }
        }
        DeadlineDecision {
            request: Ok(request),
            expired: false,
            denied: false,
        }
    }

    fn refusal(&self) -> Option<DeadlineDecision> {
        if let Some(admission) = &self.admission {
            match catch_provider_panic(|| admission.allow(), "admission metadata gate panicked") {
                Ok(true) => {}
                Ok(false) => {
                    return Some(DeadlineDecision {
                        request: Err(error(
                            ErrorKind::InvalidArgument,
                            "metadata authority refused backend admission",
                        )),
                        expired: false,
                        denied: true,
                    });
                }
                Err(failure) => {
                    return Some(DeadlineDecision {
                        request: Err(failure),
                        expired: false,
                        denied: false,
                    });
                }
            }
        }
        None
    }
    fn expired() -> DeadlineDecision {
        DeadlineDecision {
            request: Err(error(
                ErrorKind::Timeout,
                "deadline expired before backend admission",
            )),
            expired: true,
            denied: false,
        }
    }

    pub(crate) fn retire(&mut self, observation: &mut Option<DriverError>) {
        let clock = self.clock.take();
        let admission = self.admission.take();
        // Each object must unwind on its own. Dropping the aggregate inside
        // one catch can abort if the second field panics while dropping the first.
        for failure in [
            catch_provider_panic(|| drop(clock), "deadline clock cleanup panicked"),
            catch_provider_panic(|| drop(admission), "deadline admission cleanup panicked"),
        ]
        .into_iter()
        .filter_map(Result::err)
        {
            if let Some(previous) = observation {
                previous.message.push_str(&format!("; {failure}"));
            } else {
                *observation = Some(failure);
            }
        }
    }
}

impl Drop for InvocationDeadline {
    fn drop(&mut self) {
        // Submission can fail before a receipt exists. Contain both destructors
        // there as well, with no receipt to which to attach diagnostics.
        self.retire(&mut None);
    }
}

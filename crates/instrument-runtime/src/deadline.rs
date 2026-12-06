use crate::*;
use instrument_api::catalog::CatalogRequest;
use std::time::Duration;
/// Pure monotonic host time. Actors may sample this on their dedicated thread.
/// Implementations must be thread safe and must not perform I/O.
pub trait InvocationClock: Send + Sync {
    fn now(&self) -> Result<Duration>;
}
/// Single-use backend-admission deadline. Queue time counts; admitted provider
/// work still drains and this does not claim a physical interrupt guarantee.
/// Pure metadata gate, checked after the actor clock sample. No I/O, user
/// waits, provider access or callbacks under another lock. False refuses admission.
pub trait InvocationAdmission: Send + Sync {
    fn allow(&self) -> bool;
}
pub struct InvocationDeadline {
    clock: Arc<dyn InvocationClock>,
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
            clock,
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
    pub(crate) fn prepare(self, mut request: CatalogRequest) -> DeadlineDecision {
        let now = match catch_provider_panic(|| self.clock.now(), "admission clock panicked") {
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
        if let Some(admission) = self.admission {
            match catch_provider_panic(|| admission.allow(), "admission metadata gate panicked") {
                Ok(true) => {}
                Ok(false) => {
                    return DeadlineDecision {
                        request: Err(error(
                            ErrorKind::InvalidArgument,
                            "metadata authority refused backend admission",
                        )),
                        expired: false,
                        denied: true,
                    }
                }
                Err(failure) => {
                    return DeadlineDecision {
                        request: Err(failure),
                        expired: false,
                        denied: false,
                    }
                }
            }
        }
        DeadlineDecision {
            request: Ok(request),
            expired: false,
            denied: false,
        }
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
}

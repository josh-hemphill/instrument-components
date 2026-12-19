//! The same public replay scenarios run through both connector implementations.
use instrument_api::{
    Candidate, ConnectionOwnership, DriverError, Endpoint, ErrorKind::*, OpenContext,
};
#[cfg(feature = "async")]
use instrument_scpi::AsyncConnector;
use instrument_scpi::{Connector, MessageCapabilities};
use instrument_testkit::{Script, ScriptStep::*};
use std::time::Duration;

fn fixture(steps: impl IntoIterator<Item = instrument_testkit::ScriptStep>) -> Script {
    Script::new(steps).with_capabilities(MessageCapabilities {
        max_body_bytes: 4,
        raw_messages: true,
        bounded_queries: true,
        status_byte: true,
        addressed_clear: true,
        ..Default::default()
    })
}

fn context() -> OpenContext<'static> {
    use std::{collections::BTreeSet, sync::LazyLock};
    static CANDIDATE: LazyLock<Candidate> = LazyLock::new(|| Candidate {
        endpoint: Endpoint {
            scheme: "mock".into(),
            address: "fixture".into(),
        },
        identity: Default::default(),
    });
    static REQUIRED: BTreeSet<instrument_api::Operation> = BTreeSet::new();
    OpenContext {
        candidate: &CANDIDATE,
        ownership: ConnectionOwnership::Owned,
        required: &REQUIRED,
    }
}

fn completed(script: &Script, events: &[&str]) {
    assert_eq!(script.events(), events);
    assert_eq!((script.opens(), script.closes()), (1, 1));
    script.assert_complete().unwrap();
}

macro_rules! immediate {
    ($call:expr) => {
        $call
    };
}
#[cfg(feature = "async")]
macro_rules! native {
    ($call:expr) => {
        $call.await
    };
}

// Closing the message session is synchronous in both modes.
macro_rules! scenarios {
    ($connector:ident, $call:ident) => {
        #[tokio::test]
        async fn replay_and_recover() {
            let script = fixture([
                Write("*CLS".into()),
                Query("READ?".into(), Ok("1.25".into())),
                QueryBytes("BIN?".into(), 4, Ok(vec![0, 255, 10, 13])),
                Status(Ok(0x40)),
                WriteFailure("INIT".into(), DriverError::new(Transport, "injected")),
                DeviceClear(Ok(())),
                Recover(Ok(())),
                Close(Ok(())),
            ]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            $call!(io.write("*CLS")).unwrap();
            assert_eq!($call!(io.query("READ?")).unwrap(), "1.25");
            assert_eq!($call!(io.query_bytes("BIN?", 4)).unwrap(), [0, 255, 10, 13]);
            assert_eq!(
                $call!(io.read_status_byte(Duration::from_secs(1))).unwrap(),
                0x40
            );
            assert_eq!($call!(io.write("INIT")).unwrap_err().kind, Transport);
            $call!(io.device_clear()).unwrap();
            $call!(io.recover()).unwrap();
            assert_eq!(
                script.assert_complete().unwrap_err().kind,
                DriverContractViolation
            );
            io.close().unwrap();
            completed(
                &script,
                &[
                    "write:*CLS",
                    "query:READ?",
                    "raw:BIN?:4",
                    "status",
                    "write:INIT",
                    "clear:",
                    "recover:",
                    "close:",
                ],
            );
        }

        #[tokio::test]
        async fn injected_failures() {
            let script = fixture([
                Query("TXT?".into(), Err(DriverError::new(Device, "text"))),
                QueryBytes("BIN?".into(), 4, Err(DriverError::new(Transport, "raw"))),
                Status(Err(DriverError::new(Timeout, "status"))),
                DeviceClear(Err(DriverError::new(SessionNeedsRecovery, "clear"))),
                Close(Ok(())),
            ]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            let caps = io.capabilities();
            assert_eq!(caps.max_body_bytes, 4);
            assert!(
                caps.raw_messages
                    && caps.bounded_queries
                    && caps.status_byte
                    && caps.addressed_clear
            );
            assert_eq!($call!(io.query("TXT?")).unwrap_err().kind, Device);
            assert_eq!(
                $call!(io.query_bytes("BIN?", 4)).unwrap_err().kind,
                Transport
            );
            assert_eq!(
                $call!(io.read_status_byte(Duration::from_secs(1)))
                    .unwrap_err()
                    .kind,
                Timeout
            );
            assert_eq!(
                $call!(io.device_clear()).unwrap_err().kind,
                SessionNeedsRecovery
            );
            io.close().unwrap();
            completed(
                &script,
                &["query:TXT?", "raw:BIN?:4", "status", "clear:", "close:"],
            );
        }

        #[tokio::test]
        async fn bounds_and_deadlines() {
            let script = fixture([
                Query("TXT?".into(), Ok("ΩΩ".into())),
                Query("TXT?".into(), Ok("Ω".into())),
                QueryBytes("BIN?".into(), 1, Ok(vec![1, 2])),
                Status(Ok(7)),
                Close(Ok(())),
            ]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            for bound in [0, 5] {
                assert_eq!(
                    $call!(io.query_bounded("TXT?", bound)).unwrap_err().kind,
                    InvalidArgument
                );
            }
            assert_eq!(
                $call!(io.read_status_byte(Duration::ZERO))
                    .unwrap_err()
                    .kind,
                Timeout
            );
            assert!(script.events().is_empty());
            assert_eq!($call!(io.query_bounded("TXT?", 4)).unwrap(), "ΩΩ");
            assert_eq!($call!(io.query_bounded("TXT?", 1)).unwrap_err().kind, Parse);
            assert_eq!($call!(io.query_bytes("BIN?", 1)).unwrap_err().kind, Parse);
            assert_eq!(
                $call!(io.read_status_byte(Duration::from_secs(1))).unwrap(),
                7
            );
            io.close().unwrap();
            completed(
                &script,
                &["query:TXT?", "query:TXT?", "raw:BIN?:1", "status", "close:"],
            );
        }

        #[tokio::test]
        async fn violations_survive_queue_exhaustion() {
            let script = fixture([QueryBytes("BIN?".into(), 2, Ok(vec![0])), Close(Ok(()))]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            assert_eq!(
                $call!(io.query_bytes("BIN?", 3)).unwrap_err().kind,
                DriverContractViolation
            );
            io.close().unwrap();
            assert_eq!(script.events(), ["raw:BIN?:3", "close:"]);
            assert_eq!((script.opens(), script.closes()), (1, 1));
            assert_eq!(
                script.assert_complete().unwrap_err().kind,
                DriverContractViolation
            );

            // Even an identical message must not match the wrong operation.
            let script = fixture([Query("READ?".into(), Ok("1".into())), Close(Ok(()))]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            assert_eq!(
                $call!(io.write("READ?")).unwrap_err().kind,
                DriverContractViolation
            );
            io.close().unwrap();
            assert_eq!(script.events(), ["write:READ?", "close:"]);
            assert_eq!((script.opens(), script.closes()), (1, 1));
            assert_eq!(
                script.assert_complete().unwrap_err().kind,
                DriverContractViolation
            );

            let script = fixture([Write("INIT".into()), Close(Ok(()))]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            assert_eq!(
                $call!(io.write("init")).unwrap_err().kind,
                DriverContractViolation
            );
            io.close().unwrap();
            assert_eq!(script.events(), ["write:init", "close:"]);
            assert_eq!((script.opens(), script.closes()), (1, 1));
            assert_eq!(
                script.assert_complete().unwrap_err().kind,
                DriverContractViolation
            );
        }

        #[tokio::test]
        async fn failed_cleanup_is_consumed_but_extra_close_is_a_violation() {
            let script = fixture([
                Recover(Err(DriverError::new(Timeout, "recovery"))),
                Close(Err(DriverError::new(Shutdown, "close"))),
            ]);
            let mut io = $call!($connector::open(&script, &context())).unwrap();
            assert_eq!($call!(io.recover()).unwrap_err().kind, Timeout);
            assert_eq!(io.close().unwrap_err().kind, Shutdown);
            completed(&script, &["recover:", "close:"]);
            assert_eq!(io.close().unwrap_err().kind, DriverContractViolation);
            assert_eq!(script.events(), ["recover:", "close:", "close:"]);
            assert_eq!((script.opens(), script.closes()), (1, 2));
            assert_eq!(
                script.assert_complete().unwrap_err().kind,
                DriverContractViolation
            );
        }
    };
}

mod sync {
    use super::*;
    scenarios!(Connector, immediate);
}

#[cfg(feature = "async")]
mod asynchronous {
    use super::*;
    scenarios!(AsyncConnector, native);
}

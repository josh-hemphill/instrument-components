// Exercise the public session openers against the private, static VISA ABI.
use super::{shim_attr, shim_count, shim_fail, shim_reply, shim_reset};
use instrument_core::{
    address::ResourceAddress, async_session::AsyncSessionOpener, connect::ConnectOptions,
    session::SessionOpener, Error,
};
use instrument_visa::{visa_rs, SharedRm, VisaAsyncSessionOpener, VisaSessionOpener};
use std::{
    future::Future,
    task::{Context, Poll, Waker},
    time::Duration,
};

extern "C" {
    fn shim_transport(active: i32);
    fn shim_framing() -> i32;
    fn shim_terminations() -> i32;
    fn shim_transfers() -> i32;
    fn shim_complete_read();
}

// The fake provider completes in the initiating call. Never spin or wait on hardware.
fn ready<F: Future>(future: F) -> F::Output {
    let mut future = std::pin::pin!(future);
    match future
        .as_mut()
        .poll(&mut Context::from_waker(Waker::noop()))
    {
        Poll::Ready(value) => value,
        Poll::Pending => panic!("unexpected incomplete shim operation"),
    }
}

fn assert_other(error: Error) {
    let Error::Backend(cause) = error else {
        panic!("non-timeout lost backend cause")
    };
    assert!(cause.is::<visa_rs::Error>());
}

pub(super) fn verify() {
    let addr = ResourceAddress::parse("GPIB0::7::INSTR").unwrap();
    let opts = ConnectOptions::default();
    for asynchronous in [false, true] {
        for mode in [
            "framing",
            "other",
            "interface",
            "setup",
            "both",
            "term warning",
            "end warning",
            "adapter",
        ] {
            if mode == "adapter" && !asynchronous {
                continue;
            }
            unsafe {
                shim_reset();
                shim_transport(1);
                if mode == "other" {
                    shim_attr(visa_rs::vs::VI_ATTR_INTF_TYPE as _, 6);
                } else if mode == "interface" {
                    shim_attr(visa_rs::vs::VI_ATTR_RSRC_CLASS as _, 1);
                } else {
                    shim_reply(match mode {
                        "setup" | "both" => 8,
                        "term warning" => 9,
                        "end warning" => 10,
                        "adapter" => 12,
                        _ => 0,
                    });
                    shim_fail(matches!(mode, "both" | "end warning" | "adapter") as i32, 0);
                }
            }
            let rm = SharedRm::new().unwrap();
            let timeout = Duration::from_millis(250);
            let mut bytes = [0; 8];
            let count;
            let setup = matches!(
                mode,
                "setup" | "both" | "term warning" | "end warning" | "adapter"
            );
            if asynchronous {
                let opened = ready(VisaAsyncSessionOpener::new(rm.clone()).open(&addr, &opts));
                if setup {
                    check_setup(opened.err().unwrap(), mode);
                    continue;
                }
                let mut io = opened.unwrap();
                assert_framing(mode);
                ready(io.set_read_timeout(timeout)).unwrap();
                assert_framing(mode);
                unsafe {
                    shim_reply(6);
                }
                assert!(matches!(ready(io.clear()), Err(Error::Timeout)));
                assert_framing(mode);
                unsafe {
                    shim_reply(7);
                }
                assert_other(ready(io.clear()).unwrap_err());
                assert_framing(mode);
                for failure in [13, 14] {
                    unsafe {
                        shim_reply(failure);
                    }
                    assert!(
                        matches!(ready(io.read(&mut bytes)), Err(Error::Timeout)),
                        "async read timeout mode {failure}"
                    );
                    assert!(
                        matches!(ready(io.write(&[1, 10, 2])), Err(Error::Timeout)),
                        "async write timeout mode {failure}"
                    );
                }
                unsafe {
                    shim_reply(0);
                }
                ready(io.write(&[1, 10, 2])).unwrap();
                count = ready(io.read(&mut bytes)).unwrap();
                assert_eq!(unsafe { shim_transfers() }, 6);
            } else {
                let opened = VisaSessionOpener::new(rm.clone()).open(&addr, &opts);
                if setup {
                    check_setup(opened.err().unwrap(), mode);
                    continue;
                }
                let mut io = opened.unwrap();
                assert_framing(mode);
                io.set_read_timeout(timeout).unwrap();
                unsafe {
                    shim_reply(6);
                }
                assert!(matches!(io.clear(), Err(Error::Timeout)));
                unsafe {
                    shim_reply(7);
                }
                assert_other(io.clear().unwrap_err());
                unsafe {
                    shim_reply(13);
                }
                assert!(matches!(io.read(&mut bytes), Err(Error::Timeout)));
                assert!(matches!(io.write(&[1, 10, 2]), Err(Error::Timeout)));
                unsafe {
                    shim_reply(0);
                }
                io.write(&[1, 10, 2]).unwrap();
                count = io.read(&mut bytes).unwrap();
                assert_eq!(unsafe { shim_transfers() }, 4);
            }
            let expected: &[u8] = if matches!(mode, "other" | "interface") {
                &[1, 10]
            } else {
                &[1, 10, 2, 0, 255]
            };
            assert_eq!(&bytes[..count], expected);
            assert_eq!(unsafe { shim_count(0) }, 1);
        }
        failed_direct_wrap(asynchronous);
    }
    pending_handoff();
    unsafe {
        shim_transport(0);
    }
    println!("PASS session transports: sync and async framing, timeout, setup and close");
}

fn assert_framing(mode: &str) {
    assert_eq!(
        unsafe { shim_framing() },
        if matches!(mode, "other" | "interface") {
            1
        } else {
            2
        }
    );
}

fn check_setup(error: Error, mode: &str) {
    assert_eq!(unsafe { shim_count(0) }, 1);
    assert_eq!(unsafe { shim_transfers() }, 0);
    if matches!(mode, "both" | "end warning") {
        assert!(error.to_string().contains("closing it returned status"));
        assert!(
            std::error::Error::source(&error).is_some()
                || matches!(error, Error::Backend(cause) if cause.source().is_some())
        );
    } else {
        assert_other(error);
    }
}

// The sync constructor defers setup errors. The checked async constructor
// reports errors up front. Neither permits an unframed transfer.
fn failed_direct_wrap(asynchronous: bool) {
    use instrument_core::transport::Transport;
    use instrument_visa::{VisaAsyncTransport, VisaTransport};
    use visa_rs::prelude::{AccessMode, AsResourceManager};
    unsafe {
        shim_reset();
        shim_transport(1);
        shim_reply(8);
    }
    let rm = SharedRm::new().unwrap();
    let alias = std::ffi::CString::new("alias").unwrap().into();
    let session = rm
        .strong()
        .open(&alias, AccessMode::NO_LOCK, Duration::from_secs(1))
        .unwrap();
    let mut bytes = [0; 8];
    if asynchronous {
        let io = visa_rs::AsyncInstrument::new(session).unwrap();
        let error = VisaAsyncTransport::try_new(io, Default::default())
            .err()
            .unwrap();
        assert_other(error);
    } else {
        let mut io = VisaTransport::new(session);
        unsafe {
            shim_reply(0);
        }
        assert_other(io.read(&mut bytes).unwrap_err());
        assert_other(io.write(&[1]).unwrap_err());
        assert_other(io.clear().unwrap_err());
        assert_other(io.set_read_timeout(Duration::from_secs(1)).unwrap_err());
    }
    assert_eq!(unsafe { shim_count(0) }, 1);
    assert_eq!(unsafe { shim_count(1) }, 0);
}

// Upstream exposes no borrowing accessor for a live adapter. The existing
// handoff constructor must preserve pending reads and buffered completions.
fn pending_handoff() {
    use instrument_core::async_transport::AsyncTransport;
    use instrument_visa::VisaAsyncTransport;
    use tokio::io::AsyncReadExt;
    use visa_rs::prelude::{AccessMode, AsResourceManager};
    unsafe {
        shim_reset();
        shim_transport(1);
        shim_attr(visa_rs::vs::VI_ATTR_INTF_TYPE as _, 6);
        shim_reply(11);
    }
    let rm = SharedRm::new().unwrap();
    let alias = std::ffi::CString::new("serial").unwrap().into();
    let session = rm
        .strong()
        .open(&alias, AccessMode::NO_LOCK, Duration::from_secs(1))
        .unwrap();
    let mut adapter = visa_rs::InstrumentTokioAdapter::try_from(session).unwrap();
    let mut bytes = [0; 8];
    {
        let mut read = std::pin::pin!(adapter.read(&mut bytes));
        assert!(read
            .as_mut()
            .poll(&mut Context::from_waker(Waker::noop()))
            .is_pending());
    }
    let mut io = VisaAsyncTransport::new(adapter, Default::default());
    assert_eq!(
        unsafe { shim_terminations() },
        0,
        "handoff cancelled an active read"
    );
    unsafe {
        shim_complete_read();
    }
    assert_eq!(ready(io.read(&mut bytes)).unwrap(), 2);
    assert_eq!(&bytes[..2], &[1, 10]);
    assert_eq!(unsafe { shim_transfers() }, 1);
}

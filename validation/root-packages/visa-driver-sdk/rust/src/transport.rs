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
        for mode in ["framing", "other", "interface", "setup", "both"] {
            unsafe {
                shim_reset();
                shim_transport(1);
                if mode == "other" {
                    shim_attr(visa_rs::vs::VI_ATTR_INTF_TYPE as _, 6);
                } else if mode == "interface" {
                    shim_attr(visa_rs::vs::VI_ATTR_RSRC_CLASS as _, 1);
                } else if matches!(mode, "setup" | "both") {
                    shim_reply(8);
                    shim_fail((mode == "both") as i32, 0);
                }
            }
            let rm = SharedRm::new().unwrap();
            let timeout = Duration::from_millis(250);
            let mut bytes = [0; 8];
            let count;
            let setup = matches!(mode, "setup" | "both");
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
                count = ready(io.read(&mut bytes)).unwrap();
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
                count = io.read(&mut bytes).unwrap();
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
    if mode == "both" {
        assert!(error.to_string().contains("closing it returned status"));
        assert!(
            std::error::Error::source(&error).is_some()
                || matches!(error, Error::Backend(cause) if cause.source().is_some())
        );
    } else {
        assert_other(error);
    }
}

// The infallible constructors cannot return a setup error. Every I/O path
// must fail before transfer, even if the provider has since recovered.
fn failed_direct_wrap(asynchronous: bool) {
    use instrument_core::{async_transport::AsyncTransport, transport::Transport};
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
        let adapter = visa_rs::InstrumentTokioAdapter::try_from(session).unwrap();
        let mut io = VisaAsyncTransport::new(adapter, Default::default());
        unsafe {
            shim_reply(0);
        }
        assert_other(ready(io.read(&mut bytes)).unwrap_err());
        assert_other(ready(io.write(&[1])).unwrap_err());
        assert_other(ready(io.clear()).unwrap_err());
        assert_other(ready(io.set_read_timeout(Duration::from_secs(1))).unwrap_err());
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

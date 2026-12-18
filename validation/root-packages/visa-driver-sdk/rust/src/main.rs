mod transport;
use instrument_api::*;
use instrument_scpi::{coordination::*, eoi::TextTermination, *};
use instrument_visa::{message_connector::*, visa_rs::vs, SharedRm};
use std::{collections::BTreeSet, sync::Arc, time::Duration};
extern "C" {
    fn shim_reset();
    fn shim_attr(attr: u32, value: u16);
    fn shim_reply(mode: i32);
    fn shim_fail(close: i32, ifc: i32);
    fn shim_count(which: i32) -> i32;
}
fn key() -> BusKey {
    BusKey {
        provider: "static-visa-abi-proof".into(),
        board: 2,
    }
}
fn address() -> DeviceAddress {
    DeviceAddress {
        primary: 7,
        secondary: Some(4),
    }
}
fn candidate() -> Candidate {
    Candidate {
        endpoint: Endpoint {
            scheme: "scpi".into(),
            address: "alias".into(),
        },
        identity: Identity::default(),
    }
}
fn board(clear: Option<Arc<dyn InterfaceClear>>) -> BusCoordinator {
    let c = BusCoordinator::default();
    c.register_bus(key(), clear).unwrap();
    c
}
fn connector(rm: SharedRm, c: BusCoordinator, policy: TextTermination) -> GpibMessageConnector {
    GpibMessageConnector::with_text_policy(
        rm,
        c,
        vec![BusBinding {
            endpoint: candidate().endpoint,
            bus: key(),
            device: address(),
        }],
        Duration::from_secs(1),
        8192,
        b"\n",
        policy,
    )
    .unwrap()
}
fn open(source: &GpibMessageConnector) -> Result<Box<dyn MessageIo>> {
    source.open(&OpenContext {
        candidate: &candidate(),
        ownership: ConnectionOwnership::Owned,
        required: &BTreeSet::new(),
    })
}
fn main() -> Result<()> {
    transport::verify();
    unsafe {
        shim_reset();
    }
    let rm = SharedRm::new().unwrap();
    for (attr, value) in [
        (vs::VI_ATTR_RSRC_CLASS, 1),
        (vs::VI_ATTR_INTF_NUM, 3),
        (vs::VI_ATTR_INTF_TYPE, 6),
        (vs::VI_ATTR_GPIB_PRIMARY_ADDR, 8),
        (vs::VI_ATTR_GPIB_SECONDARY_ADDR, 65535),
    ] {
        unsafe {
            shim_reset();
            shim_attr(attr, value);
        }
        let source = connector(rm.clone(), board(None), TextTermination::LineFeed);
        assert_eq!(
            open(&source).err().unwrap().kind,
            ErrorKind::DriverContractViolation
        );
        assert_eq!(unsafe { shim_count(0) }, 1);
        unsafe {
            shim_attr(0, 0);
        }
        open(&source)?.close()?;
    }
    for policy in [TextTermination::LineFeed, TextTermination::EndOfMessage] {
        unsafe {
            shim_reset();
        }
        let c = board(None);
        let local_rm = SharedRm::new().unwrap();
        let source = connector(local_rm, c, policy);
        let mut io = open(&source)?;
        drop(source);
        assert_eq!(unsafe { shim_count(3) }, 0);
        assert_eq!(unsafe { shim_count(4) }, 7);
        let mut lease = io.begin_transaction(false)?.unwrap();
        {
            let _scope = lease.context().unwrap().enter();
            unsafe {
                shim_reply(if policy == TextTermination::LineFeed {
                    1
                } else {
                    2
                });
            }
            assert_eq!(io.query("TEXT?")?, "42");
            unsafe {
                shim_reply(0);
            }
            let bytes = io.query_bytes("RAW?", 8192)?;
            let expected: Vec<_> = (0..4096).map(|i| (i % 256) as u8).chain([13, 10]).collect();
            assert_eq!(bytes, expected);
            assert_eq!(io.read_status_byte(Duration::from_secs(1))?, 13);
            io.device_clear()?;
            assert_eq!(unsafe { shim_count(1) }, 1);
            lease.complete()?;
        }
        drop(lease);
        io.close()?;
        drop(io);
        assert_eq!(unsafe { shim_count(3) }, 1);
    }
    for mode in [3, 4, 5] {
        unsafe {
            shim_reset();
            shim_reply(mode);
        }
        let c = board(None);
        let source = connector(rm.clone(), c.clone(), TextTermination::LineFeed);
        let mut io = open(&source)?;
        let lease = io.begin_transaction(false)?.unwrap();
        {
            let _scope = lease.context().unwrap().enter();
            let error = if mode == 5 {
                io.read_status_byte(Duration::from_secs(1)).err().unwrap()
            } else {
                io.query_bytes("BAD?", 8192).unwrap_err()
            };
            assert_eq!(error.kind, ErrorKind::Parse);
        }
        drop(lease);
        assert!(c.needs_recovery(&key(), address())?);
        io.close()?;
    }
    unsafe {
        shim_reset();
        shim_fail(1, 0);
    }
    let c = board(None);
    let source = connector(rm.clone(), c.clone(), TextTermination::LineFeed);
    let mut io = open(&source)?;
    assert_eq!(io.close().unwrap_err().kind, ErrorKind::Transport);
    io.close()?;
    assert_eq!(unsafe { shim_count(0) }, 1);
    let mut next = open(&source)?;
    assert_eq!(
        next.begin_transaction(false).err().unwrap().kind,
        ErrorKind::SessionNeedsRecovery
    );
    let mut lease = next.begin_transaction(true)?.unwrap();
    {
        let _scope = lease.context().unwrap().enter();
        next.device_clear()?;
        lease.complete()?;
    }
    drop(lease);
    next.close()?;
    for (attr, value) in [
        (vs::VI_ATTR_INTF_NUM, 3),
        (vs::VI_ATTR_GPIB_SYS_CNTRL_STATE, 0),
    ] {
        unsafe {
            shim_reset();
            shim_attr(attr, value);
        }
        assert_eq!(
            VisaInterfaceClear::open(&rm, "GPIB2::INTFC", key(), Duration::from_secs(1))
                .err()
                .unwrap()
                .kind,
            ErrorKind::InvalidArgument
        );
    }
    unsafe {
        shim_reset();
    }
    let clear = Arc::new(VisaInterfaceClear::open(
        &rm,
        "GPIB2::INTFC",
        key(),
        Duration::from_secs(1),
    )?);
    for wrong in [
        BusKey {
            provider: key().provider,
            board: 3,
        },
        BusKey {
            provider: "other-provider".into(),
            board: 2,
        },
    ] {
        let rejected = BusCoordinator::default();
        assert_eq!(
            rejected
                .register_bus(wrong, Some(clear.clone()))
                .unwrap_err()
                .kind,
            ErrorKind::InvalidArgument
        );
        assert_eq!(unsafe { shim_count(2) }, 0);
    }
    let c = board(Some(clear));
    unsafe {
        shim_fail(0, 1);
    }
    assert_eq!(
        c.abort_bus(&key(), Duration::from_secs(1))
            .unwrap_err()
            .kind,
        ErrorKind::Timeout
    );
    assert!(c.snapshot(&key())?.failed);
    unsafe {
        shim_fail(0, 0);
    }
    c.abort_bus(&key(), Duration::from_secs(1))?;
    assert!(!c.snapshot(&key())?.failed);
    assert_eq!(unsafe { shim_count(2) }, 2);
    println!("PASS actual Rust VISA ABI: admission, END/count, raw bytes, status, SDC, close retirement and IFC retry; no hardware");
    Ok(())
}

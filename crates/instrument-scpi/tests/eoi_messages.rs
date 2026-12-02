use instrument_api::*;
use instrument_scpi::{eoi::*, *};
use std::{
    collections::VecDeque,
    sync::{Arc, Mutex},
    time::Duration,
};
#[derive(Default)]
struct State {
    reads: VecDeque<(Vec<u8>, bool)>,
    writes: Vec<Vec<u8>>,
    max_buffers: Vec<usize>,
    clear: usize,
    closed: usize,
}
struct Port(Arc<Mutex<State>>);
impl EoiPort for Port {
    fn write_complete(&mut self, b: &[u8], left: Duration) -> Result<()> {
        assert!(!left.is_zero());
        self.0.lock().unwrap().writes.push(b.to_vec());
        Ok(())
    }
    fn read(&mut self, b: &mut [u8], left: Duration) -> Result<(usize, bool)> {
        assert!(!left.is_zero());
        let mut s = self.0.lock().unwrap();
        s.max_buffers.push(b.len());
        let (mut next, end) = s
            .reads
            .pop_front()
            .ok_or_else(|| DriverError::new(ErrorKind::Timeout, "missing END"))?;
        let n = b.len().min(next.len());
        b[..n].copy_from_slice(&next[..n]);
        if n < next.len() {
            next.drain(..n);
            s.reads.push_front((next, end));
            Ok((n, false))
        } else {
            Ok((n, end))
        }
    }
    fn read_status_byte(&mut self, _: Duration) -> Result<u8> {
        Ok(8)
    }
    fn device_clear(&mut self, _: Duration) -> Result<()> {
        self.0.lock().unwrap().clear += 1;
        Ok(())
    }
    fn close(&mut self) -> Result<()> {
        self.0.lock().unwrap().closed += 1;
        Ok(())
    }
}
fn io(frames: Vec<(Vec<u8>, bool)>) -> (EoiMessageIo<Port>, Arc<Mutex<State>>) {
    let state = Arc::new(Mutex::new(State {
        reads: frames.into(),
        ..Default::default()
    }));
    (
        EoiMessageIo::new(Port(state.clone()), Duration::from_secs(1), 13000, b"\n").unwrap(),
        state,
    )
}
#[test]
fn eoi_retains_embedded_lf_cr_and_exact_large_message() {
    let mut expected = b"a\r\nb\n".to_vec();
    expected.extend(vec![b'x'; 12000]);
    let (mut io, s) = io(vec![(expected.clone(), true)]);
    assert_eq!(io.query_bytes("D7,T4", expected.len()).unwrap(), expected);
    let state = s.lock().unwrap();
    assert_eq!(state.writes, vec![b"D7,T4\n".to_vec()]);
    assert!(state.max_buffers.iter().all(|n| *n <= 4096));
}
#[test]
fn raw_status_cr_is_payload_and_not_a_terminator() {
    for last in [0, 10, 13] {
        let (mut io, _) = io(vec![(vec![0x22, last], true)]);
        assert_eq!(io.query_bytes("D6,T4", 2).unwrap(), vec![0x22, last]);
    }
}
#[test]
fn text_requires_complete_lf_eoi_and_rejects_extra_records() {
    for bytes in [
        b"1".to_vec(),
        b"1\n2\n".to_vec(),
        b"1\r".to_vec(),
        vec![0xff, 10],
        b"1\t\n".to_vec(),
    ] {
        let (mut io, _) = io(vec![(bytes, true)]);
        assert_eq!(
            io.query_bounded("Q?", 256).unwrap_err().kind,
            ErrorKind::Parse
        );
    }
    let (mut io, _) = io(vec![(b"1\n".to_vec(), false)]);
    assert_eq!(
        io.query_bounded("Q?", 256).unwrap_err().kind,
        ErrorKind::Timeout
    );
}
#[test]
fn operation_budget_is_enforced_before_native_read_allocation() {
    let (mut io, s) = io(vec![(vec![b'x'; 257], true)]);
    assert_eq!(
        io.query_bytes("Q?", 256).unwrap_err().kind,
        ErrorKind::Parse
    );
    assert_eq!(s.lock().unwrap().max_buffers, vec![257]);
}
#[test]
fn text_body_preserves_whitespace_without_block_decoding() {
    let (mut io, _) = io(vec![(b" 1 \r\n".to_vec(), true)]);
    assert_eq!(io.query_bounded("Q?", 4).unwrap(), " 1 ");
}

#[test]
fn eoi_only_ascii_requires_explicit_host_policy() {
    let (mut io, _) = io(vec![(b"1".to_vec(), true)]);
    io = io.with_text_termination(TextTermination::EndOfMessage);
    assert_eq!(io.query_bounded("Q?", 256).unwrap(), "1");
}

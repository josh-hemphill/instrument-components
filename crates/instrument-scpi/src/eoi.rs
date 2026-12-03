//! Bounded synchronous complete-message adapter for EOI-aware hosts. Native
//! providers must report END independently of termination characters/counts.
use crate::*;
use std::time::{Duration, Instant};
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum TextTermination {
    LineFeed,
    EndOfMessage,
}
pub trait EoiPort: Send {
    fn write_complete(&mut self, bytes: &[u8], remaining: Duration) -> Result<()>;
    /// Writes into caller-owned bounded storage. END must reflect native EOI.
    fn read(&mut self, buffer: &mut [u8], remaining: Duration) -> Result<(usize, bool)>;
    fn read_status_byte(&mut self, remaining: Duration) -> Result<u8>;
    fn device_clear(&mut self, remaining: Duration) -> Result<()>;
    fn close(&mut self) -> Result<()>;
}
pub struct EoiMessageIo<P: EoiPort> {
    port: P,
    timeout: Duration,
    max: usize,
    terminator: Vec<u8>,
    closed: bool,
    text_termination: TextTermination,
}
impl<P: EoiPort> EoiMessageIo<P> {
    pub fn new(port: P, timeout: Duration, max: usize, terminator: &[u8]) -> Result<Self> {
        if timeout.is_zero()
            || timeout > Duration::from_secs(3600)
            || max == 0
            || max > 1_000_000
            || ![b"\n".as_slice(), b"\r\n".as_slice(), b"".as_slice()].contains(&terminator)
        {
            return Err(error(
                ErrorKind::InvalidArgument,
                "invalid complete-message host policy",
            ));
        }
        Ok(Self {
            port,
            timeout,
            max,
            terminator: terminator.into(),
            closed: false,
            text_termination: TextTermination::LineFeed,
        })
    }
    pub fn with_text_termination(mut self, mode: TextTermination) -> Self {
        self.text_termination = mode;
        self
    }
    fn remaining(&self, start: Instant) -> Result<Duration> {
        self.timeout
            .checked_sub(start.elapsed())
            .filter(|v| !v.is_zero())
            .ok_or_else(|| error(ErrorKind::Timeout, "complete-message deadline exceeded"))
    }
    fn send(&mut self, message: &str, start: Instant) -> Result<()> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "message resource closed"));
        }
        if message.is_empty()
            || message.len() > 65536
            || !message
                .bytes()
                .all(|b| b.is_ascii() && !b.is_ascii_control())
        {
            return Err(error(ErrorKind::InvalidArgument, "invalid message body"));
        }
        let mut bytes = message.as_bytes().to_vec();
        bytes.extend(&self.terminator);
        let left = self.remaining(start)?;
        self.port.write_complete(&bytes, left)?;
        self.remaining(start)?;
        Ok(())
    }
    fn receive(&mut self, max: usize, start: Instant) -> Result<Vec<u8>> {
        let mut bytes = vec![0; max + 1];
        let mut total = 0;
        loop {
            let left = self.remaining(start)?;
            let end = (total + 4096).min(bytes.len());
            let (n, eoi) = self.port.read(&mut bytes[total..end], left)?;
            self.remaining(start)?;
            if n == 0 || n > end - total {
                return Err(error(ErrorKind::Transport, "invalid native read progress"));
            }
            total += n;
            if total > max {
                return Err(error(
                    ErrorKind::Parse,
                    "complete message exceeds allocation bound",
                ));
            }
            if eoi {
                bytes.truncate(total);
                return Ok(bytes);
            }
            if total == bytes.len() {
                return Err(error(ErrorKind::Parse, "missing native END"));
            }
        }
    }
}
impl<P: EoiPort> MessageIo for EoiMessageIo<P> {
    fn capabilities(&self) -> MessageCapabilities {
        MessageCapabilities {
            max_body_bytes: self.max,
            end_of_message: true,
            raw_messages: true,
            status_byte: true,
            addressed_clear: true,
            bounded_queries: true,
            ..Default::default()
        }
    }
    fn write(&mut self, message: &str) -> Result<()> {
        self.send(message, Instant::now())
    }
    fn query(&mut self, message: &str) -> Result<String> {
        self.query_bounded(message, 256.min(self.max))
    }
    fn query_bounded(&mut self, message: &str, max: usize) -> Result<String> {
        if max == 0 || max > self.max {
            return Err(error(
                ErrorKind::InvalidArgument,
                "query bound exceeds host policy",
            ));
        }
        let start = Instant::now();
        self.send(message, start)?;
        let mut bytes = self.receive(max + 2, start)?;
        if self.text_termination == TextTermination::LineFeed && !bytes.ends_with(b"\n") {
            return Err(error(
                ErrorKind::Parse,
                "text response requires LF and native END",
            ));
        }
        if bytes.ends_with(b"\n") {
            bytes.pop();
            if bytes.ends_with(b"\r") {
                bytes.pop();
            }
        }
        if bytes.len() > max
            || bytes.is_empty()
            || !bytes.iter().all(|b| b.is_ascii() && !b.is_ascii_control())
        {
            return Err(error(
                ErrorKind::Parse,
                "invalid single ASCII response body",
            ));
        }
        String::from_utf8(bytes).map_err(|_| error(ErrorKind::Parse, "invalid ASCII"))
    }
    fn query_bytes(&mut self, message: &str, max: usize) -> Result<Vec<u8>> {
        if max == 0 || max > self.max {
            return Err(error(
                ErrorKind::InvalidArgument,
                "raw bound exceeds host policy",
            ));
        }
        let start = Instant::now();
        self.send(message, start)?;
        self.receive(max, start)
    }
    fn read_status_byte(&mut self, remaining: Duration) -> Result<u8> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "message resource closed"));
        }
        if remaining.is_zero() {
            return Err(error(ErrorKind::Timeout, "status deadline exceeded"));
        }
        let start = Instant::now();
        let budget = remaining.min(self.timeout);
        let v = self.port.read_status_byte(budget)?;
        if start.elapsed() >= budget {
            return Err(error(ErrorKind::Timeout, "late status byte"));
        }
        Ok(v)
    }
    fn device_clear(&mut self) -> Result<()> {
        if self.closed {
            return Err(error(ErrorKind::SessionClosed, "message resource closed"));
        }
        let start = Instant::now();
        self.port.device_clear(self.timeout)?;
        self.remaining(start)?;
        Ok(())
    }
    fn close(&mut self) -> Result<()> {
        if !self.closed {
            self.port.close()?;
            self.closed = true;
        }
        Ok(())
    }
}

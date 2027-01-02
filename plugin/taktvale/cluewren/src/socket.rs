use crate::proof;
use std::{
    io::{self, Read, Write},
    net::{Shutdown, SocketAddr, TcpStream},
    os::windows::io::AsRawSocket,
    sync::{Mutex, MutexGuard, OnceLock, PoisonError},
    time::Duration,
};
use windows::Win32::{Foundation::HANDLE, System::IO::CancelIoEx};

const CONNECT: Duration = Duration::from_secs(2);
// A peer that takes nothing for so long is given up, as whoever reads may wait for the one that writes.
const STUCK: Duration = Duration::from_secs(30);
pub const LARGEST: u64 = 16 * 1024 * 1024;
const LARGEST_HEAD: usize = 16 * 1024;
const MASK: u8 = 0x80;
const FIN: u8 = 0x80;
const MORE: u8 = 0;
const TEXT: u8 = 1;
const BINARY: u8 = 2;
const CLOSE: u8 = 8;
const PING: u8 = 9;
const PONG: u8 = 10;
const DONE: u16 = 1000;

pub enum Heard {
    Text(String),
    Closed { code: u16, reason: String },
    Lost(String),
}

// A WebSocket of RFC 6455 on this machine: no TLS, no extensions. Any thread may close it while others wait in it.
#[derive(Default)]
pub struct Socket {
    stream: OnceLock<TcpStream>,
    closed: Mutex<bool>,
    // Holds whether the closing frame has gone out, after which nothing may follow.
    sending: Mutex<bool>,
}

fn lock<T>(of: &Mutex<T>) -> MutexGuard<'_, T> {
    of.lock().unwrap_or_else(PoisonError::into_inner)
}

impl Socket {
    pub fn open(&self, to: SocketAddr, path: &str) -> Result<(), String> {
        let stream = TcpStream::connect_timeout(&to, CONNECT).map_err(|e| e.to_string())?;
        let closed = lock(&self.closed);
        if *closed {
            return Err("closed".into());
        }
        let mut stream = self.stream.get_or_init(|| stream);
        drop(closed);
        let key = proof::to_base64(&proof::random::<16>());
        let asked = format!(
            "GET {path} HTTP/1.1\r\nHost: {to}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\
             Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n"
        );
        let answer = stream
            .set_nodelay(true)
            .and_then(|()| stream.set_write_timeout(Some(STUCK)))
            .and_then(|()| stream.write_all(asked.as_bytes()))
            .and_then(|()| head(stream));
        let head = answer.map_err(|e| e.to_string())?;
        switched(&head, &proof::accept(&key))
    }
    fn stream(&self) -> io::Result<&TcpStream> {
        self.stream.get().ok_or(io::ErrorKind::NotConnected.into())
    }
    pub fn send(&self, text: &[u8]) -> bool {
        self.put(TEXT, text).is_ok()
    }
    fn put(&self, kind: u8, said: &[u8]) -> io::Result<()> {
        self.write(lock(&self.sending), kind, said)
    }
    fn write(&self, mut over: MutexGuard<bool>, kind: u8, said: &[u8]) -> io::Result<()> {
        let mut stream = self.stream()?;
        if *over {
            return Err(io::ErrorKind::BrokenPipe.into());
        }
        *over = kind == CLOSE;
        stream.write_all(&frame(kind, said, proof::random()))
    }
    pub fn hear(&self) -> Heard {
        self.listen()
            .unwrap_or_else(|e| Heard::Lost(format!("the connection dropped ({e})")))
    }
    fn listen(&self) -> io::Result<Heard> {
        let mut stream = self.stream()?;
        let wrong = |why: &str| Ok(Heard::Lost(why.into()));
        let (mut message, mut begun) = (vec![], false);
        loop {
            let mut start = [0; 2];
            stream.read_exact(&mut start)?;
            let (kind, last) = (start[0] & 0x0f, start[0] & FIN != 0);
            let size = match start[1] {
                126 => {
                    let mut size = [0; 2];
                    stream.read_exact(&mut size)?;
                    u16::from_be_bytes(size).into()
                }
                127 => {
                    let mut size = [0; 8];
                    stream.read_exact(&mut size)?;
                    u64::from_be_bytes(size)
                }
                size => size.into(),
            };
            let control = kind >= CLOSE;
            let fits = match kind {
                TEXT | BINARY => !begun,
                MORE => begun,
                CLOSE | PING | PONG => last && size <= 125,
                _ => false,
            };
            if start[0] & 0x70 != 0 || start[1] & MASK != 0 || !fits {
                return wrong("a frame that breaks the protocol");
            }
            if kind == BINARY {
                return wrong("a message that is no text");
            }
            if !control && size > LARGEST - message.len() as u64 {
                return wrong("a message over the limit");
            }
            let mut aside = vec![];
            let into = if control { &mut aside } else { &mut message };
            if stream.take(size).read_to_end(into)? as u64 != size {
                return Err(io::ErrorKind::UnexpectedEof.into());
            }
            match kind {
                PING => match self.put(PONG, &aside) {
                    Err(e) if e.kind() != io::ErrorKind::BrokenPipe => return Err(e),
                    _ => continue,
                },
                PONG => continue,
                CLOSE => {
                    if let Ok(free) = self.sending.try_lock() {
                        let _ = self.write(free, CLOSE, aside.get(..2).unwrap_or_default());
                    }
                    let code = aside.first_chunk().map_or(1005, |c| u16::from_be_bytes(*c));
                    let reason = String::from_utf8_lossy(aside.get(2..).unwrap_or_default());
                    return Ok(Heard::Closed {
                        code,
                        reason: reason.into_owned(),
                    });
                }
                _ => begun = true,
            }
            if last {
                return match String::from_utf8(message) {
                    Ok(text) => Ok(Heard::Text(text)),
                    Err(_) => wrong("a message that is no text"),
                };
            }
        }
    }
    pub fn finish(&self) {
        let _ = self.put(CLOSE, &DONE.to_be_bytes());
    }
    pub fn close(&self) {
        *lock(&self.closed) = true;
        if let Some(stream) = self.stream.get() {
            let _ = stream.shutdown(Shutdown::Both);
            // Windows lets a write that already waits go on waiting after a shutdown.
            let _ = unsafe { CancelIoEx(HANDLE(stream.as_raw_socket() as *mut _), None) };
        }
    }
}

fn frame(kind: u8, said: &[u8], mask: [u8; 4]) -> Vec<u8> {
    let mut out = Vec::with_capacity(said.len() + 14);
    out.push(FIN | kind);
    match said.len() {
        n @ 0..=125 => out.push(MASK | n as u8),
        n @ 126..=0xffff => {
            out.push(MASK | 126);
            out.extend((n as u16).to_be_bytes())
        }
        n => {
            out.push(MASK | 127);
            out.extend((n as u64).to_be_bytes())
        }
    }
    out.extend(mask);
    out.extend(said.iter().zip(mask.iter().cycle()).map(|(b, m)| b ^ m));
    out
}

// Byte by byte, as what follows the head belongs to the first frame.
fn head(mut stream: &TcpStream) -> io::Result<String> {
    let mut head = vec![];
    while !head.ends_with(b"\r\n\r\n") {
        let mut byte = [0];
        stream.read_exact(&mut byte)?;
        head.extend(byte);
        if head.len() > LARGEST_HEAD {
            return Err(io::ErrorKind::InvalidData.into());
        }
    }
    Ok(String::from_utf8_lossy(&head).into_owned())
}

fn switched(head: &str, accept: &str) -> Result<(), String> {
    let mut lines = head.lines();
    let status = lines.next().and_then(|l| l.split(' ').nth(1));
    if status != Some("101") {
        return Err(format!(
            "it answered HTTP {}",
            status.and_then(|s| s.parse::<u16>().ok()).unwrap_or(0)
        ));
    }
    let fields: Vec<_> = lines.filter_map(|l| l.split_once(':')).collect();
    let of = |name: &str| {
        let field = fields.iter().find(|f| f.0.eq_ignore_ascii_case(name));
        field.map(|f| f.1.trim())
    };
    let asked = of("Sec-WebSocket-Accept") == Some(accept)
        && of("Upgrade").is_some_and(|v| v.eq_ignore_ascii_case("websocket"))
        && of("Connection").is_some_and(|v| {
            v.split(',')
                .any(|v| v.trim().eq_ignore_ascii_case("upgrade"))
        });
    let more = of("Sec-WebSocket-Extensions").or(of("Sec-WebSocket-Protocol"));
    match asked && more.is_none() {
        true => Ok(()),
        false => Err("it did not open a WebSocket".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{net::TcpListener, sync::Arc, thread, time::Instant};

    // The other side of a connection, and the address it listens at.
    fn pair(after: impl FnOnce(TcpStream) + Send + 'static) -> Arc<Socket> {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let to = listener.local_addr().unwrap();
        thread::spawn(move || {
            let mut stream = listener.accept().unwrap().0;
            let asked = head(&stream).unwrap();
            let key = asked
                .lines()
                .find_map(|l| l.strip_prefix("Sec-WebSocket-Key: "))
                .unwrap();
            let accept = proof::accept(key);
            let said = format!(
                "HTTP/1.1 101 Switching Protocols\r\nupgrade: WebSocket\r\nconnection: keep-alive, upgrade\r\nsec-websocket-accept: {accept}\r\n\r\n"
            );
            stream.write_all(said.as_bytes()).unwrap();
            after(stream)
        });
        let socket = Arc::new(Socket::default());
        socket.open(to, "/v1/bridge").unwrap();
        socket
    }
    fn told(bytes: &'static [u8]) -> Heard {
        pair(move |mut stream| {
            stream.write_all(bytes).unwrap();
            let _ = stream.read_to_end(&mut vec![]);
        })
        .hear()
    }

    #[test]
    fn a_message_comes_whole_out_of_its_parts() {
        let Heard::Text(text) = told(b"\x01\x02ab\x89\x01!\x80\x01c") else {
            panic!("no text")
        };
        assert_eq!(text, "abc");
        let Heard::Closed { code, reason } = told(b"\x88\x06\x03\xf0host") else {
            panic!("not closed")
        };
        assert_eq!((code, &reason[..]), (1008, "host"))
    }

    #[test]
    fn what_breaks_the_protocol_ends_the_connection() {
        for bytes in [
            &b"\x81\x81\0\0\0\0a"[..],
            b"\xc1\x01a",
            b"\x80\x01a",
            b"\x01\x01a\x81\x01b",
            b"\x82\x01a",
            b"\x81\x01\xff",
            b"\x09\x01a",
            b"\x89\x7e\0\x7e",
            b"\x81\x7f\0\0\0\0\x01\0\0\x01",
            b"\x81\x7f\xff\xff\xff\xff\xff\xff\xff\xff",
        ] {
            assert!(matches!(told(bytes), Heard::Lost(_)), "{bytes:?}")
        }
    }

    #[test]
    fn a_frame_is_masked_and_says_its_length() {
        assert_eq!(
            frame(TEXT, b"ab", [1, 2, 3, 4]),
            b"\x81\x82\x01\x02\x03\x04\x60\x60"
        );
        assert_eq!(frame(TEXT, &[0; 126], [0; 4])[..4], [0x81, 0xfe, 0, 126]);
        assert_eq!(
            frame(TEXT, &[0; 65536], [0; 4])[..10],
            [0x81, 0xff, 0, 0, 0, 0, 0, 1, 0, 0]
        )
    }

    #[test]
    fn closing_wakes_whoever_reads_or_writes() {
        let (hold, held) = std::sync::mpsc::channel::<()>();
        let socket = pair(move |stream| {
            let _ = held.recv();
            drop(stream)
        });
        let (reader, writer) = (socket.clone(), socket.clone());
        let reading = thread::spawn(move || assert!(matches!(reader.hear(), Heard::Lost(_))));
        let writing = thread::spawn(move || while writer.send(&vec![b'a'; 1 << 20]) {});
        thread::sleep(Duration::from_millis(300));
        assert!(!reading.is_finished() && !writing.is_finished());
        socket.close();
        let until = Instant::now() + Duration::from_secs(5);
        while !(reading.is_finished() && writing.is_finished()) && Instant::now() < until {
            thread::sleep(Duration::from_millis(10))
        }
        assert_eq!([reading.is_finished(), writing.is_finished()], [true; 2]);
        reading.join().unwrap();
        drop(hold)
    }

    #[test]
    fn only_the_answer_to_this_request_opens_it() {
        let good = "HTTP/1.1 101 X\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: a=\r\n\r\n";
        assert_eq!(switched(good, "a="), Ok(()));
        assert!(switched(good, "b=").is_err());
        assert!(
            switched(&good.replace("101", "302"), "a=")
                .unwrap_err()
                .contains("302")
        );
        for (this, that) in [
            ("Connection: Upgrade", "Connection: close"),
            ("Connection", "Sec-WebSocket-Protocol: x\r\nConnection"),
        ] {
            assert!(switched(&good.replace(this, that), "a=").is_err())
        }
    }
}

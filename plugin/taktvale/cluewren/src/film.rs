use crate::{link::Link, proof, window::Window};
use serde_json::json;
use std::{
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering::Relaxed},
        mpsc::{Receiver, RecvTimeoutError, Sender, channel},
    },
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
use windows::{
    Win32::{
        Graphics::{
            Gdi::{
                BI_RGB, BITMAPINFO, BITMAPINFOHEADER, CreateCompatibleDC, CreateDIBSection,
                DIB_RGB_COLORS, DeleteDC, DeleteObject, GdiFlush, HBITMAP, HDC, HGDIOBJ,
                SelectObject,
            },
            Imaging::{
                CLSID_WICImagingFactory, GUID_ContainerFormatJpeg, GUID_WICPixelFormat24bppBGR,
                GUID_WICPixelFormat32bppBGR, IWICBitmapSource, IWICImagingFactory,
                WICBitmapDitherTypeNone, WICBitmapEncoderNoCache, WICBitmapInterpolationModeFant,
                WICBitmapPaletteTypeCustom,
            },
        },
        Storage::Xps::{PRINT_WINDOW_FLAGS, PW_CLIENTONLY, PrintWindow},
        System::Com::{
            CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, IStream,
            STATFLAG_NONAME, STATSTG, STREAM_SEEK_SET,
            StructuredStorage::{IPropertyBag2, PROPBAG2},
        },
        UI::{Shell::SHCreateMemStream, WindowsAndMessaging::PW_RENDERFULLCONTENT},
    },
    core::{Interface, PWSTR, VARIANT, w},
};

const LARGEST_SIDE: u32 = 8192;
const LARGEST_JPEG: usize = 11 * 1024 * 1024;
pub const NO_PICTURE: &str =
    "The game's window is minimized or closed: there is no picture to take";

#[derive(Clone, Copy)]
pub struct Shape {
    pub side: u32,
    pub quality: f32,
}
enum Job {
    Record {
        session: u64,
        every: Duration,
        shape: Shape,
    },
    Stop {
        session: u64,
        id: Option<u64>,
    },
    Still {
        session: u64,
        id: u64,
        shape: Shape,
    },
}

pub struct Film {
    jobs: Sender<Job>,
}

impl Film {
    pub fn new(window: Window, link: Link, clock: Arc<AtomicU64>) -> std::io::Result<Self> {
        let (jobs, todo) = channel();
        let work = move || shoot(window, &link, &clock, &todo);
        thread::Builder::new()
            .name("cluewren film".into())
            .spawn(work)?;
        Ok(Self { jobs })
    }
    fn ask(&self, job: Job) {
        let _ = self.jobs.send(job);
    }
    pub fn record(&self, session: u64, fps: f64, shape: Shape) {
        let every = Duration::from_secs_f64(1. / fps.clamp(0.1, 60.));
        self.ask(Job::Record {
            session,
            every,
            shape,
        })
    }
    pub fn stop(&self, session: u64, id: Option<u64>) {
        self.ask(Job::Stop { session, id })
    }
    pub fn still(&self, session: u64, id: u64, shape: Shape) {
        self.ask(Job::Still { session, id, shape })
    }
}

pub fn fit([w, h]: [u32; 2], side: u32) -> [u32; 2] {
    let scale = (f64::from(side.max(1)) / f64::from(w.max(h).max(1))).min(1.);
    [w, h].map(|v| ((f64::from(v) * scale).round() as u32).max(1))
}

struct Reel {
    session: u64,
    every: Duration,
    shape: Shape,
    next: Instant,
    frames: u64,
}

fn shoot(window: Window, link: &Link, clock: &AtomicU64, todo: &Receiver<Job>) {
    let studio = Studio::open();
    if let Err(e) = &studio {
        eprintln!("Cluewren: there will be no pictures: {e}")
    }
    let take = |shape| {
        studio
            .as_ref()
            .map_err(|e| (500, e.to_string()))
            .and_then(|s| s.take(window, shape))
    };
    let time = || f64::from_bits(clock.load(Relaxed));
    let mut reel: Option<Reel> = None;
    loop {
        let wait = reel.as_ref().map_or(Duration::from_secs(3600), |r| {
            r.next.saturating_duration_since(Instant::now())
        });
        match todo.recv_timeout(wait) {
            Ok(Job::Record {
                session,
                every,
                shape,
            }) => {
                reel = Some(Reel {
                    session,
                    every,
                    shape,
                    next: Instant::now(),
                    frames: 0,
                })
            }
            Ok(Job::Stop { session, id }) => {
                let frames = reel.take().map_or(0, |r| r.frames);
                if let Some(id) = id {
                    link.answer(
                        session,
                        id,
                        Ok(json!({ "recording": false, "frames": frames })),
                        time(),
                    )
                }
            }
            Ok(Job::Still { session, id, shape }) => {
                let t = time();
                let said = take(shape)
                    .map(|(jpeg, [w, h])| json!({ "width": w, "height": h, "t": t, "jpeg": jpeg }));
                link.answer(session, id, said, t)
            }
            Err(RecvTimeoutError::Timeout) => {}
            Err(RecvTimeoutError::Disconnected) => return,
        }
        let Some(r) = reel.as_mut().filter(|r| r.next <= Instant::now()) else {
            continue;
        };
        r.next = (r.next + r.every).max(Instant::now());
        let t = time();
        let wall = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_secs_f64();
        if let Ok((jpeg, [w, h])) = take(r.shape) {
            r.frames += 1;
            let said = json!({ "type": "frame", "n": r.frames, "t": t, "wall": wall, "width": w, "height": h, "jpeg": jpeg });
            link.picture(r.session, said)
        }
    }
}

struct Studio {
    factory: IWICImagingFactory,
}
struct Canvas {
    dc: HDC,
    bitmap: HBITMAP,
    old: HGDIOBJ,
}
impl Drop for Canvas {
    fn drop(&mut self) {
        unsafe {
            SelectObject(self.dc, self.old);
            let _ = DeleteObject(self.bitmap);
            let _ = DeleteDC(self.dc);
        }
    }
}

impl Studio {
    fn open() -> windows::core::Result<Self> {
        unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
            Ok(Self {
                factory: CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER)?,
            })
        }
    }
    fn take(&self, window: Window, shape: Shape) -> Result<(String, [u32; 2]), (u16, String)> {
        let size = window
            .size()
            .filter(|s| s.iter().all(|&v| v <= LARGEST_SIDE))
            .ok_or((409, NO_PICTURE.to_owned()))?;
        let pixels = print(window, size).ok_or((
            409,
            "Windows gave no picture of the game's window".to_owned(),
        ))?;
        let small = fit(size, shape.side);
        let jpeg = self
            .encode(&pixels, size, small, shape.quality)
            .map_err(|e| (500, e.to_string()))?;
        match jpeg.len() <= LARGEST_JPEG {
            true => Ok((proof::to_base64(&jpeg), small)),
            false => Err((
                413,
                "The picture is too large to send: ask for a smaller max_dim or quality".into(),
            )),
        }
    }
    fn encode(
        &self,
        pixels: &[u8],
        [w, h]: [u32; 2],
        [to_w, to_h]: [u32; 2],
        quality: f32,
    ) -> windows::core::Result<Vec<u8>> {
        unsafe {
            let whole = self.factory.CreateBitmapFromMemory(
                w,
                h,
                &GUID_WICPixelFormat32bppBGR,
                w * 4,
                pixels,
            )?;
            let scaler = self.factory.CreateBitmapScaler()?;
            scaler.Initialize(&whole, to_w, to_h, WICBitmapInterpolationModeFant)?;
            let plain = self.factory.CreateFormatConverter()?;
            plain.Initialize(
                &scaler,
                &GUID_WICPixelFormat24bppBGR,
                WICBitmapDitherTypeNone,
                None,
                0.,
                WICBitmapPaletteTypeCustom,
            )?;
            let out: IStream =
                SHCreateMemStream(None).ok_or_else(windows::core::Error::from_win32)?;
            let encoder = self
                .factory
                .CreateEncoder(&GUID_ContainerFormatJpeg, std::ptr::null())?;
            encoder.Initialize(&out, WICBitmapEncoderNoCache)?;
            let (mut frame, mut options) = (None, None::<IPropertyBag2>);
            encoder.CreateNewFrame(&mut frame, &mut options)?;
            let frame = frame.ok_or_else(windows::core::Error::empty)?;
            if let Some(options) = &options {
                let name = w!("ImageQuality");
                let option = PROPBAG2 {
                    pstrName: PWSTR(name.as_ptr().cast_mut()),
                    ..Default::default()
                };
                options.Write(1, &option, &VARIANT::from(quality))?
            }
            frame.Initialize(options.as_ref())?;
            frame.SetSize(to_w, to_h)?;
            let mut format = GUID_WICPixelFormat24bppBGR;
            frame.SetPixelFormat(&mut format)?;
            frame.WriteSource(&plain.cast::<IWICBitmapSource>()?, std::ptr::null())?;
            frame.Commit()?;
            encoder.Commit()?;
            let mut about = STATSTG::default();
            out.Stat(&mut about, STATFLAG_NONAME)?;
            out.Seek(0, STREAM_SEEK_SET, None)?;
            let mut jpeg = vec![0; about.cbSize as usize];
            let mut read = 0;
            out.Read(jpeg.as_mut_ptr().cast(), jpeg.len() as u32, Some(&mut read))
                .ok()?;
            jpeg.truncate(read as usize);
            Ok(jpeg)
        }
    }
}

fn print(window: Window, [w, h]: [u32; 2]) -> Option<Vec<u8>> {
    unsafe {
        let header = BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w as i32,
            biHeight: -(h as i32),
            biPlanes: 1,
            biBitCount: 32,
            biCompression: BI_RGB.0,
            ..Default::default()
        };
        let info = BITMAPINFO {
            bmiHeader: header,
            ..Default::default()
        };
        let mut bits = std::ptr::null_mut();
        let dc = CreateCompatibleDC(None);
        let Ok(bitmap) = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut bits, None, 0) else {
            let _ = DeleteDC(dc);
            return None;
        };
        let _canvas = Canvas {
            dc,
            bitmap,
            old: SelectObject(dc, bitmap),
        };
        let flags = PRINT_WINDOW_FLAGS(PW_CLIENTONLY.0 | PW_RENDERFULLCONTENT);
        let printed =
            window.ours() && PrintWindow(window.raw(), dc, flags).as_bool() && GdiFlush().as_bool();
        printed.then(|| {
            std::slice::from_raw_parts(bits.cast::<u8>(), w as usize * h as usize * 4).to_vec()
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_picture_fits_its_longer_side_and_never_grows() {
        assert_eq!(fit([1920, 1080], 960), [960, 540]);
        assert_eq!(fit([300, 1200], 600), [150, 600]);
        assert_eq!(fit([640, 360], 960), [640, 360]);
        assert_eq!(fit([4000, 2], 100), [100, 1])
    }

    #[test]
    fn a_jpeg_is_made_of_pixels() {
        let studio = Studio::open().unwrap();
        let pixels: Vec<u8> = (0..64 * 32)
            .flat_map(|i| {
                if i < 64 * 16 {
                    [0, 0, 255, 0]
                } else {
                    [255, 0, 0, 0]
                }
            })
            .collect();
        let jpeg = studio.encode(&pixels, [64, 32], [32, 16], 0.75).unwrap();
        assert_eq!(jpeg[..3], [0xff, 0xd8, 0xff]);
        let rough = studio.encode(&pixels, [64, 32], [32, 16], 0.01).unwrap();
        assert!(rough.len() < jpeg.len())
    }
}

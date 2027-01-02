use raw_window_handle::{HasWindowHandle, RawWindowHandle};
use windows::Win32::{
    Foundation::{HWND, LPARAM, POINT, RECT, WPARAM},
    Graphics::Gdi::ClientToScreen,
    UI::WindowsAndMessaging::{GetClientRect, GetWindowThreadProcessId, IsIconic, PostMessageW},
};

#[derive(Clone, Copy, Debug)]
pub struct Window(isize);

impl Window {
    pub fn of(window: &impl HasWindowHandle) -> Option<Self> {
        match window.window_handle().ok()?.as_raw() {
            RawWindowHandle::Win32(raw) => Some(Self(raw.hwnd.get())).filter(|w| w.ours()),
            _ => None,
        }
    }
    pub fn raw(self) -> HWND {
        HWND(self.0 as *mut _)
    }
    // Asked before every use: Windows gives the number of a closed window to another one, of any program.
    pub fn ours(self) -> bool {
        let mut process = 0;
        unsafe { GetWindowThreadProcessId(self.raw(), Some(&mut process)) };
        process == std::process::id()
    }
    pub fn size(self) -> Option<[u32; 2]> {
        let mut r = RECT::default();
        unsafe {
            if !self.ours()
                || IsIconic(self.raw()).as_bool()
                || GetClientRect(self.raw(), &mut r).is_err()
            {
                return None;
            }
        }
        Some([r.right as u32, r.bottom as u32]).filter(|s| s.iter().all(|&v| v > 0))
    }
    pub fn post(self, message: u32, w: usize, l: isize) -> bool {
        self.ours() && unsafe { PostMessageW(self.raw(), message, WPARAM(w), LPARAM(l)) }.is_ok()
    }
    pub fn on_desktop(self, [x, y]: [i32; 2]) -> [i32; 2] {
        let mut at = POINT { x, y };
        unsafe {
            let _ = ClientToScreen(self.raw(), &mut at);
        }
        [at.x, at.y]
    }
}

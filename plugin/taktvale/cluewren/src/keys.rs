#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Press {
    Key { code: u16, letter: u16 },
    Button(Button),
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Button {
    Left,
    Right,
    Middle,
    Back,
    Forward,
}
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Input {
    Press(Press),
    Wheel(f64),
}

// Unreal's name, Taktvale's name, the scan code (0x100: extended) and the virtual key. The Windows keys and the lock
// keys are left out: they belong to the system.
const KEYS: &[(&str, &str, u16, u16)] = &[
    ("Escape", "Escape", 0x01, 0x1b),
    ("One", "Digit1", 0x02, 0x31),
    ("Two", "Digit2", 0x03, 0x32),
    ("Three", "Digit3", 0x04, 0x33),
    ("Four", "Digit4", 0x05, 0x34),
    ("Five", "Digit5", 0x06, 0x35),
    ("Six", "Digit6", 0x07, 0x36),
    ("Seven", "Digit7", 0x08, 0x37),
    ("Eight", "Digit8", 0x09, 0x38),
    ("Nine", "Digit9", 0x0a, 0x39),
    ("Zero", "Digit0", 0x0b, 0x30),
    ("Hyphen", "Minus", 0x0c, 0xbd),
    ("Equals", "Equal", 0x0d, 0xbb),
    ("BackSpace", "Backspace", 0x0e, 0x08),
    ("Tab", "Tab", 0x0f, 0x09),
    ("Q", "Q", 0x10, 0x51),
    ("W", "W", 0x11, 0x57),
    ("E", "E", 0x12, 0x45),
    ("R", "R", 0x13, 0x52),
    ("T", "T", 0x14, 0x54),
    ("Y", "Y", 0x15, 0x59),
    ("U", "U", 0x16, 0x55),
    ("I", "I", 0x17, 0x49),
    ("O", "O", 0x18, 0x4f),
    ("P", "P", 0x19, 0x50),
    ("LeftBracket", "BracketLeft", 0x1a, 0xdb),
    ("RightBracket", "BracketRight", 0x1b, 0xdd),
    ("Enter", "Enter", 0x1c, 0x0d),
    ("LeftControl", "ControlLeft", 0x1d, 0xa2),
    ("A", "A", 0x1e, 0x41),
    ("S", "S", 0x1f, 0x53),
    ("D", "D", 0x20, 0x44),
    ("F", "F", 0x21, 0x46),
    ("G", "G", 0x22, 0x47),
    ("H", "H", 0x23, 0x48),
    ("J", "J", 0x24, 0x4a),
    ("K", "K", 0x25, 0x4b),
    ("L", "L", 0x26, 0x4c),
    ("Semicolon", "Semicolon", 0x27, 0xba),
    ("Apostrophe", "Quote", 0x28, 0xde),
    ("Tilde", "Backquote", 0x29, 0xc0),
    ("LeftShift", "ShiftLeft", 0x2a, 0xa0),
    ("Backslash", "Backslash", 0x2b, 0xdc),
    ("Z", "Z", 0x2c, 0x5a),
    ("X", "X", 0x2d, 0x58),
    ("C", "C", 0x2e, 0x43),
    ("V", "V", 0x2f, 0x56),
    ("B", "B", 0x30, 0x42),
    ("N", "N", 0x31, 0x4e),
    ("M", "M", 0x32, 0x4d),
    ("Comma", "Comma", 0x33, 0xbc),
    ("Period", "Period", 0x34, 0xbe),
    ("Slash", "Slash", 0x35, 0xbf),
    ("RightShift", "ShiftRight", 0x36, 0xa1),
    ("Multiply", "NumpadMultiply", 0x37, 0x6a),
    ("LeftAlt", "AltLeft", 0x38, 0xa4),
    ("SpaceBar", "Space", 0x39, 0x20),
    ("F1", "F1", 0x3b, 0x70),
    ("F2", "F2", 0x3c, 0x71),
    ("F3", "F3", 0x3d, 0x72),
    ("F4", "F4", 0x3e, 0x73),
    ("F5", "F5", 0x3f, 0x74),
    ("F6", "F6", 0x40, 0x75),
    ("F7", "F7", 0x41, 0x76),
    ("F8", "F8", 0x42, 0x77),
    ("F9", "F9", 0x43, 0x78),
    ("F10", "F10", 0x44, 0x79),
    ("NumPadSeven", "Numpad7", 0x47, 0x67),
    ("NumPadEight", "Numpad8", 0x48, 0x68),
    ("NumPadNine", "Numpad9", 0x49, 0x69),
    ("Subtract", "NumpadSubtract", 0x4a, 0x6d),
    ("NumPadFour", "Numpad4", 0x4b, 0x64),
    ("NumPadFive", "Numpad5", 0x4c, 0x65),
    ("NumPadSix", "Numpad6", 0x4d, 0x66),
    ("Add", "NumpadAdd", 0x4e, 0x6b),
    ("NumPadOne", "Numpad1", 0x4f, 0x61),
    ("NumPadTwo", "Numpad2", 0x50, 0x62),
    ("NumPadThree", "Numpad3", 0x51, 0x63),
    ("NumPadZero", "Numpad0", 0x52, 0x60),
    ("Decimal", "NumpadDecimal", 0x53, 0x6e),
    ("IntlBackslash", "IntlBackslash", 0x56, 0xe2),
    ("F11", "F11", 0x57, 0x7a),
    ("F12", "F12", 0x58, 0x7b),
    ("IntlRo", "IntlRo", 0x73, 0xc1),
    ("IntlYen", "IntlYen", 0x7d, 0xdc),
    ("NumpadEnter", "NumpadEnter", 0x11c, 0x0d),
    ("RightControl", "ControlRight", 0x11d, 0xa3),
    ("Divide", "NumpadDivide", 0x135, 0x6f),
    ("RightAlt", "AltRight", 0x138, 0xa5),
    ("Home", "Home", 0x147, 0x24),
    ("Up", "ArrowUp", 0x148, 0x26),
    ("PageUp", "PageUp", 0x149, 0x21),
    ("Left", "ArrowLeft", 0x14b, 0x25),
    ("Right", "ArrowRight", 0x14d, 0x27),
    ("End", "End", 0x14f, 0x23),
    ("Down", "ArrowDown", 0x150, 0x28),
    ("PageDown", "PageDown", 0x151, 0x22),
    ("Insert", "Insert", 0x152, 0x2d),
    ("Delete", "Delete", 0x153, 0x2e),
];
const BUTTONS: &[(&str, Button)] = &[
    ("LeftMouseButton", Button::Left),
    ("RightMouseButton", Button::Right),
    ("MiddleMouseButton", Button::Middle),
    ("ThumbMouseButton", Button::Back),
    ("ThumbMouseButton2", Button::Forward),
];
const OTHERS: &[(&str, &str)] = &[
    ("ctrl", "LeftControl"),
    ("control", "LeftControl"),
    ("shift", "LeftShift"),
    ("alt", "LeftAlt"),
    ("esc", "Escape"),
    ("return", "Enter"),
    ("lmb", "LeftMouseButton"),
    ("rmb", "RightMouseButton"),
    ("mmb", "MiddleMouseButton"),
];

pub fn find(name: &str, value: f64) -> Option<Input> {
    let name = name.trim();
    let name = OTHERS
        .iter()
        .find(|(other, _)| name.eq_ignore_ascii_case(other))
        .map_or(name, |x| x.1);
    let digit = name.len() == 1 && name.as_bytes()[0].is_ascii_digit();
    let key = KEYS.iter().find(|(unreal, own, ..)| {
        unreal.eq_ignore_ascii_case(name)
            || own.eq_ignore_ascii_case(name)
            || digit && own.strip_prefix("Digit") == Some(name)
    });
    if let Some(&(_, _, code, letter)) = key {
        return Some(Input::Press(Press::Key { code, letter }));
    }
    if let Some(&(_, button)) = BUTTONS
        .iter()
        .find(|(known, _)| known.eq_ignore_ascii_case(name))
    {
        return Some(Input::Press(Press::Button(button)));
    }
    let wheel = [
        ("MouseScrollUp", 1.),
        ("MouseScrollDown", -1.),
        ("MouseWheelAxis", value),
    ];
    wheel
        .into_iter()
        .find(|(known, _)| known.eq_ignore_ascii_case(name))
        .map(|(_, notches)| Input::Wheel(notches))
}

// What the kit presses: Unreal's name of a key that the game calls by Taktvale's.
pub fn unreal(name: &str) -> &str {
    KEYS.iter()
        .find(|(_, own, ..)| own.eq_ignore_ascii_case(name.trim()))
        .map_or(name, |k| k.0)
}

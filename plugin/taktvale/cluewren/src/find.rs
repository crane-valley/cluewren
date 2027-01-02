use crate::proof;
use serde_json::{Value, json};
use std::{
    ffi::c_void,
    fs::{self, File, Metadata, OpenOptions},
    io::{self, Read},
    net::{IpAddr, Ipv4Addr, Ipv6Addr, SocketAddr},
    os::windows::{
        fs::{MetadataExt, OpenOptionsExt},
        io::AsRawHandle,
    },
    path::{Path, PathBuf},
};
use windows::Win32::{
    Foundation::{CloseHandle, HANDLE, HLOCAL, LocalFree, WAIT_TIMEOUT},
    Security::{
        Authorization::{GetSecurityInfo, SE_FILE_OBJECT},
        EqualSid, GetTokenInformation, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID,
        TOKEN_QUERY, TOKEN_USER, TokenUser,
    },
    Storage::FileSystem::{
        FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS, FILE_FLAG_OPEN_REPARSE_POINT,
        FILE_READ_ATTRIBUTES, FILE_SHARE_DELETE, FILE_SHARE_READ, FILE_SHARE_WRITE, READ_CONTROL,
    },
    System::Threading::{
        GetCurrentProcess, OpenProcess, OpenProcessToken, PROCESS_SYNCHRONIZE, WaitForSingleObject,
    },
};

pub const PROTOCOL: u64 = 2;
pub const RELEASES: &str = "The cluewren command and this plugin are of different releases: install the same release of both";
const LARGEST: u64 = 64 * 1024;
const SECRET: usize = 32;

pub struct Advert {
    file: PathBuf,
}

impl Advert {
    pub fn write(folder: &Path, id: &str, project: &str) -> io::Result<Self> {
        let pid = std::process::id();
        let said = json!({
            "pid": pid, "id": id, "engine": "taktvale", "engine_version": crate::ENGINE_VERSION, "plugin_version": crate::VERSION,
            "protocol_min": PROTOCOL, "protocol_max": PROTOCOL, "project_dir": project, "host": "game",
        });
        let editors = folder.join("editors");
        fs::create_dir_all(&editors)?;
        let (file, half) = (
            editors.join(format!("{pid}.json")),
            editors.join(format!("{pid}.json.tmp")),
        );
        fs::write(&half, said.to_string())?;
        fs::rename(&half, &file)?;
        Ok(Self { file })
    }
    pub fn withdraw(&self) {
        let _ = fs::remove_file(&self.file);
    }
}
impl Drop for Advert {
    fn drop(&mut self) {
        self.withdraw()
    }
}

#[derive(Debug, PartialEq)]
pub struct Address {
    pub to: SocketAddr,
    pub path: String,
    pub secret: Vec<u8>,
}

#[derive(Debug, PartialEq)]
pub enum Look {
    Nothing,
    Refused(String),
    Invited(Address),
}

pub struct Invites {
    file: PathBuf,
    id: String,
    seen: u64,
}

impl Invites {
    pub fn new(folder: &Path, id: &str) -> Self {
        Self {
            file: folder
                .join("invites")
                .join(format!("{}.json", std::process::id())),
            id: id.into(),
            seen: 0,
        }
    }
    // An invite counts once: whatever came of it, the next look waits for another.
    pub fn look(&mut self) -> Look {
        let Ok((written, text)) = self.read() else {
            return Look::Nothing;
        };
        if written == self.seen {
            return Look::Nothing;
        }
        self.seen = written;
        text.map_or_else(Look::Refused, |text| judge(&text, &self.id))
    }
    fn read(&self) -> io::Result<(u64, Result<String, String>)> {
        let folder = self.file.parent().unwrap_or(&self.file);
        // Held open without sharing its deletion, so that no other folder can take its place before the file is open.
        let folder = OpenOptions::new()
            .access_mode(READ_CONTROL.0 | FILE_READ_ATTRIBUTES.0)
            .share_mode(FILE_SHARE_READ.0 | FILE_SHARE_WRITE.0)
            .custom_flags(FILE_FLAG_BACKUP_SEMANTICS.0 | FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(folder)?;
        let name = self.file.display();
        let not_mine = |f: &File, m: &Metadata| {
            let mine = m.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0 && owned(f);
            let why = format!("{name} isn't owned by this user: refused");
            (!mine).then(|| (m.last_write_time(), Err(why)))
        };
        if let Some(refused) = not_mine(&folder, &folder.metadata()?) {
            return Ok(refused);
        }
        let file = OpenOptions::new()
            .read(true)
            .share_mode(FILE_SHARE_READ.0 | FILE_SHARE_DELETE.0)
            .custom_flags(FILE_FLAG_OPEN_REPARSE_POINT.0)
            .open(&self.file)?;
        let about = file.metadata()?;
        if let Some(refused) = not_mine(&file, &about) {
            return Ok(refused);
        }
        let mut bytes = Vec::new();
        file.take(LARGEST + 1).read_to_end(&mut bytes)?;
        let text = String::from_utf8(bytes)
            .ok()
            .filter(|t| t.len() as u64 <= LARGEST);
        Ok((
            about.last_write_time(),
            text.ok_or(format!("{name} isn't an invite")),
        ))
    }
}

fn judge(text: &str, id: &str) -> Look {
    let refused = |why: &str| Look::Refused(why.into());
    let said: Value = match serde_json::from_str(text) {
        Ok(said @ Value::Object(_)) => said,
        _ => return refused("The invite can't be read"),
    };
    if said["editor_id"].as_str() != Some(id) {
        return Look::Nothing;
    }
    if said["protocol"].as_u64() != Some(PROTOCOL) {
        return refused(RELEASES);
    }
    let Some(secret) = said["secret"]
        .as_str()
        .and_then(proof::from_base64)
        .filter(|s| s.len() >= SECRET)
    else {
        return refused("The invite has no usable secret");
    };
    if !said["pid"]
        .as_u64()
        .and_then(|pid| pid.try_into().ok())
        .is_some_and(runs)
    {
        return refused("The run this game was invited to has ended");
    }
    match address(said["url"].as_str().unwrap_or_default()) {
        Some((to, path)) => Look::Invited(Address { to, path, secret }),
        None => refused("The invite's address isn't ws:// on this machine: refused"),
    }
}

fn address(url: &str) -> Option<(SocketAddr, String)> {
    let (authority, path) = url.strip_prefix("ws://")?.split_once('/')?;
    let (host, port): (IpAddr, _) = if let Some(port) = authority.strip_prefix("127.0.0.1:") {
        (Ipv4Addr::LOCALHOST.into(), port)
    } else {
        (
            Ipv6Addr::LOCALHOST.into(),
            authority.strip_prefix("[::1]:")?,
        )
    };
    let plain = |text: &str, more: &str| {
        text.chars()
            .all(|c| c.is_ascii_alphanumeric() || more.contains(c))
    };
    let port = Some(port)
        .filter(|p| p.chars().all(|c| c.is_ascii_digit()))?
        .parse()
        .ok()
        .filter(|&p| p != 0)?;
    plain(path, "/-_.").then(|| ((host, port).into(), format!("/{path}")))
}

fn runs(pid: u32) -> bool {
    unsafe {
        let Ok(process) = OpenProcess(PROCESS_SYNCHRONIZE, false, pid) else {
            return false;
        };
        let runs = WaitForSingleObject(process, 0) == WAIT_TIMEOUT;
        let _ = CloseHandle(process);
        runs
    }
}

fn owned(file: &File) -> bool {
    unsafe {
        let (mut owner, mut descriptor) = (PSID::default(), PSECURITY_DESCRIPTOR::default());
        let asked = GetSecurityInfo(
            HANDLE(file.as_raw_handle()),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION,
            Some(&mut owner),
            None,
            None,
            None,
            Some(&mut descriptor),
        );
        if asked.is_err() {
            return false;
        }
        let mut token = HANDLE::default();
        let mut mine = false;
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token).is_ok() {
            // In words of eight bytes, as TOKEN_USER holds a pointer.
            let mut user = [0u64; 32];
            let mut size = size_of_val(&user) as u32;
            let told = GetTokenInformation(
                token,
                TokenUser,
                Some(user.as_mut_ptr().cast::<c_void>()),
                size,
                &mut size,
            );
            mine = told.is_ok()
                && EqualSid(owner, (*user.as_ptr().cast::<TOKEN_USER>()).User.Sid).is_ok();
            let _ = CloseHandle(token);
        }
        LocalFree(HLOCAL(descriptor.0));
        mine
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "0123456789abcdef0123456789abcdef";

    fn invite() -> Value {
        json!({
            "url": "ws://127.0.0.1:5123/v1/bridge", "secret": proof::to_base64(&[5; 32]), "pid": std::process::id(),
            "born": 1, "started": "2027-01-02T00:00:00Z", "protocol": 2, "editor_id": ID,
        })
    }
    fn with(name: &str, value: Value) -> Look {
        let mut said = invite();
        said[name] = value;
        judge(&said.to_string(), ID)
    }
    fn refusal(look: Look) -> String {
        match look {
            Look::Refused(why) => why,
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn a_good_invite_gives_the_address() {
        let address = Address {
            to: "127.0.0.1:5123".parse().unwrap(),
            path: "/v1/bridge".into(),
            secret: vec![5; 32],
        };
        assert_eq!(judge(&invite().to_string(), ID), Look::Invited(address))
    }

    #[test]
    fn an_invite_is_refused_for_what_is_wrong_with_it() {
        assert_eq!(with("editor_id", json!("another")), Look::Nothing);
        assert_eq!(refusal(with("protocol", json!(3))), RELEASES);
        assert!(refusal(with("secret", json!(proof::to_base64(&[5; 31])))).contains("secret"));
        assert!(refusal(with("secret", json!("not base64"))).contains("secret"));
        assert!(refusal(with("pid", json!(0))).contains("ended"));
        assert!(refusal(with("url", json!("ws://10.0.0.1:5123/v1/bridge"))).contains("address"));
        assert!(refusal(judge("[]", ID)).contains("read"));
        assert!(refusal(judge("{", ID)).contains("read"))
    }

    #[test]
    fn only_a_plain_address_on_this_machine_is_taken() {
        let six = ("[::1]:80".parse().unwrap(), "/x".into());
        assert_eq!(address("ws://[::1]:80/x"), Some(six));
        for bad in [
            "wss://127.0.0.1:5/x",
            "http://127.0.0.1:5/x",
            "ws://127.0.0.1/x",
            "ws://127.0.0.1:/x",
            "ws://127.0.0.1:0/x",
            "ws://127.0.0.1:65536/x",
            "ws://127.0.0.1:+5/x",
            "ws://127.0.0.1:5",
            "ws://localhost:5/x",
            "ws://user@127.0.0.1:5/x",
            "ws://127.0.0.1:5@evil.example/x",
            "ws://127.0.0.1:5\\@evil.example/x",
            "ws://127.0.0.1.evil.example:5/x",
            "ws://127.0.0.1:5/x y",
            "ws://127.0.0.1:5/x?y",
            "ws://127.0.0.1:5/%2e",
        ] {
            assert_eq!(address(bad), None, "{bad}")
        }
    }

    struct Folder(PathBuf);
    impl Folder {
        fn new() -> Self {
            let name: String = proof::random::<8>()
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect();
            let path = std::env::temp_dir().join(format!("cluewren-test-{name}"));
            fs::create_dir_all(path.join("invites")).unwrap();
            take_from_administrators(&path.join("invites"));
            Self(path)
        }
        fn put(&self, text: &str) {
            let file = self
                .0
                .join("invites")
                .join(format!("{}.json", std::process::id()));
            fs::write(&file, text).unwrap();
            take_from_administrators(&file)
        }
    }
    fn take_from_administrators(path: &Path) {
        let said = std::process::Command::new("icacls")
            .arg(path)
            .args(["/setowner", &std::env::var("USERNAME").unwrap(), "/q"])
            .output()
            .unwrap();
        assert!(said.status.success(), "{said:?}")
    }
    impl Drop for Folder {
        fn drop(&mut self) {
            let _ = fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn an_invite_counts_once_and_a_later_one_again() {
        let folder = Folder::new();
        let mut invites = Invites::new(&folder.0, ID);
        assert_eq!(invites.look(), Look::Nothing);
        folder.put(&invite().to_string());
        assert!(matches!(invites.look(), Look::Invited(_)));
        assert_eq!(invites.look(), Look::Nothing);
        std::thread::sleep(std::time::Duration::from_millis(20));
        folder.put(&invite().to_string());
        assert!(matches!(invites.look(), Look::Invited(_)))
    }

    #[test]
    fn a_folder_that_is_a_link_is_refused() {
        let (real, fake) = (Folder::new(), Folder::new());
        real.put(&invite().to_string());
        fs::remove_dir(fake.0.join("invites")).unwrap();
        let (link, target) = (fake.0.join("invites"), real.0.join("invites"));
        let made = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&link)
            .arg(&target)
            .output()
            .unwrap();
        assert!(made.status.success());
        assert!(refusal(Invites::new(&fake.0, ID).look()).contains("refused"));
        fs::remove_dir_all(&target).unwrap();
        assert!(refusal(Invites::new(&fake.0, ID).look()).contains("refused"));
        fs::remove_dir(link).unwrap()
    }

    #[test]
    fn a_file_over_the_limit_is_no_invite() {
        let folder = Folder::new();
        folder.put(&format!("{}{}", invite(), " ".repeat(LARGEST as usize)));
        assert!(refusal(Invites::new(&folder.0, ID).look()).contains("isn't an invite"))
    }

    #[test]
    fn an_advert_says_who_is_there_until_it_is_withdrawn() {
        let folder = Folder::new();
        let advert = Advert::write(&folder.0, ID, "D:\\games\\first").unwrap();
        let file = folder
            .0
            .join("editors")
            .join(format!("{}.json", std::process::id()));
        let said: Value = serde_json::from_str(&fs::read_to_string(&file).unwrap()).unwrap();
        assert_eq!(
            [&said["id"], &said["engine"], &said["host"]],
            [ID, "taktvale", "game"]
        );
        assert_eq!(said["project_dir"], "D:\\games\\first");
        drop(advert);
        assert!(!file.exists())
    }
}

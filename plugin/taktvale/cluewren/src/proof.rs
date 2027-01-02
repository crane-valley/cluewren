use windows::Win32::Security::Cryptography::{
    BCRYPT_ALG_HANDLE, BCRYPT_HMAC_SHA256_ALG_HANDLE, BCRYPT_SHA1_ALG_HANDLE,
    BCRYPT_USE_SYSTEM_PREFERRED_RNG, BCryptGenRandom, BCryptHash,
};

pub const BRAIN: &str = "brain-proof";
pub const PLUGIN: &str = "plugin-proof";

pub fn random<const N: usize>() -> [u8; N] {
    let mut bytes = [0; N];
    let status = unsafe { BCryptGenRandom(None, &mut bytes, BCRYPT_USE_SYSTEM_PREFERRED_RNG) };
    assert!(
        status.is_ok(),
        "no random numbers from the system: {status:?}"
    );
    bytes
}

fn hash<const N: usize>(of: BCRYPT_ALG_HANDLE, secret: Option<&[u8]>, said: &[u8]) -> [u8; N] {
    let mut out = [0; N];
    let status = unsafe { BCryptHash(of, secret, said, &mut out) };
    assert!(status.is_ok(), "no hash from the system: {status:?}");
    out
}
fn mac(secret: &[u8], parts: &[&[u8]]) -> [u8; 32] {
    hash(BCRYPT_HMAC_SHA256_ALG_HANDLE, Some(secret), &parts.concat())
}

// What a WebSocket server answers to a client's key, RFC 6455 section 4.2.2.
pub fn accept(key: &str) -> String {
    let said = format!("{key}258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
    to_base64(&hash::<20>(BCRYPT_SHA1_ALG_HANDLE, None, said.as_bytes()))
}

pub fn hello(secret: &[u8], nonce: &[u8; 32], project: &str) -> [u8; 32] {
    mac(secret, &[b"hello\0", nonce, b"\0", project.as_bytes()])
}

pub fn prove(secret: &[u8], role: &str, plugin: &[u8; 32], brain: &[u8; 32]) -> [u8; 32] {
    mac(secret, &[role.as_bytes(), b"\0", plugin, brain])
}

pub fn verify(
    secret: &[u8],
    role: &str,
    plugin: &[u8; 32],
    brain: &[u8; 32],
    proof: &[u8],
) -> bool {
    let expected = prove(secret, role, plugin, brain);
    let differs = expected
        .iter()
        .zip(proof)
        .fold(0, |all, (a, b)| all | (a ^ b));
    proof.len() == expected.len() && std::hint::black_box(differs) == 0
}

const LETTERS: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";

pub fn to_base64(bytes: &[u8]) -> String {
    let mut out = String::with_capacity(bytes.len().div_ceil(3) * 4);
    for chunk in bytes.chunks(3) {
        let word = (0..3).fold(0, |word, i| {
            word << 8 | u32::from(chunk.get(i).copied().unwrap_or(0))
        });
        for i in 0..4 {
            let letter = LETTERS[(word >> (18 - 6 * i) & 63) as usize];
            out.push(if i <= chunk.len() {
                letter as char
            } else {
                '='
            })
        }
    }
    out
}

pub fn from_base64(text: &str) -> Option<Vec<u8>> {
    let text = text.as_bytes();
    let filled = text
        .strip_suffix(b"==")
        .or(text.strip_suffix(b"="))
        .unwrap_or(text);
    if !text.len().is_multiple_of(4) {
        return None;
    }
    let mut out = Vec::with_capacity(text.len() / 4 * 3);
    for chunk in filled.chunks(4) {
        let mut word = 0;
        for &letter in chunk {
            word = word << 6 | LETTERS.iter().position(|&l| l == letter)? as u32
        }
        word <<= 6 * (4 - chunk.len());
        out.extend_from_slice(&word.to_be_bytes()[1..chunk.len()])
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02x}")).collect()
    }

    #[test]
    fn proofs_are_hmac_sha256_over_role_and_nonces() {
        // RFC 4231, test case 2.
        let known = mac(b"Jefe", &[b"what do ya want ", b"for nothing?"]);
        assert_eq!(
            hex(&known),
            "5bdcc146bf60754e6a042426089575c75a003f089d2739839dec58b964ec3843"
        );
        let (secret, plugin, brain) = ([7; 32], [1; 32], [2; 32]);
        assert_eq!(
            prove(&secret, BRAIN, &plugin, &brain),
            mac(&secret, &[b"brain-proof\0", &[1; 32], &[2; 32]])
        );
        assert_eq!(
            hello(&secret, &plugin, "D:\\g"),
            mac(&secret, &[b"hello\0", &[1; 32], b"\0D:\\g"])
        )
    }

    #[test]
    fn a_proof_counts_for_its_role_secret_and_nonces_alone() {
        let (secret, plugin, brain) = ([7; 32], [1; 32], [2; 32]);
        let proof = prove(&secret, BRAIN, &plugin, &brain);
        assert!(verify(&secret, BRAIN, &plugin, &brain, &proof));
        assert!(!verify(&secret, PLUGIN, &plugin, &brain, &proof));
        assert!(!verify(&[8; 32], BRAIN, &plugin, &brain, &proof));
        assert!(!verify(&secret, BRAIN, &brain, &plugin, &proof));
        assert!(!verify(&secret, BRAIN, &plugin, &brain, &proof[..31]));
        assert!(!verify(&secret, BRAIN, &plugin, &brain, &[]))
    }

    #[test]
    fn a_servers_answer_to_a_key_is_the_one_of_the_standard() {
        assert_eq!(
            accept("dGhlIHNhbXBsZSBub25jZQ=="),
            "s3pPLMBiTxaQ9kYGzzhZRbK+xOo="
        )
    }

    #[test]
    fn base64_goes_there_and_back() {
        for (plain, coded) in [
            ("", ""),
            ("f", "Zg=="),
            ("fo", "Zm8="),
            ("foo", "Zm9v"),
            ("foob", "Zm9vYg=="),
            ("fooba", "Zm9vYmE="),
        ] {
            assert_eq!(to_base64(plain.as_bytes()), coded);
            assert_eq!(from_base64(coded).as_deref(), Some(plain.as_bytes()))
        }
        for bad in ["Zg", "Zg=", "Z===", "====", "Zm9v\n", "Zm 9", "=Zm9"] {
            assert_eq!(from_base64(bad), None, "{bad}")
        }
    }
}

package tv.engine;

/** Portable implementations of source-format algorithms verified against supplied native libraries. */
public final class PortableNativeCrypto {
    private static final byte[] AMNS_EXT_MASK = java.util.HexFormat.of().parseHex("677267726566726276647265677468746276766d");
    private static final byte[] AMNS_BYTE_MASK=java.util.HexFormat.of().parseHex("416f777540323032364e657743727970746f21");
    private static final int INPUT_LIMIT = 32 * 1024 * 1024;
    private PortableNativeCrypto() { }

    /** Identified source integer-vector transform, including native signed overflow and output digits. */
    public static byte[] czlc(byte[] input) {
        return challenge(input, false);
    }

    /** Current ARM64 ABI has a paired loop with a wide first-lane index addition. */
    public static byte[] czlcCurrent(byte[] input) {
        return challenge(input, true);
    }

    private static byte[] challenge(byte[] input, boolean pairedWideIndex) {
        if(input==null)return null;
        bounded(input);
        if(input.length==0 || (input.length&3)!=0)return new byte[0];
        int count=input.length/4;
        var words=java.nio.ByteBuffer.wrap(input).order(java.nio.ByteOrder.BIG_ENDIAN);
        long total=count;
        while(words.hasRemaining())total+=words.getInt();
        int exponent=(int)(total%6)+6;
        long state=1;
        for(int i=0;i<exponent;i++)state*=6;
        // These are format normalization steps, not saturation or an arithmetic overflow repair.
        if(state<6666)state*=count;
        else if(state>66666666)state/=count;
        words.rewind();
        for(int index=0;index<count;index++) {
            int value=words.getInt();
            long cube=(long)value*value*value;
            long indexed = pairedWideIndex && (index & 1) == 0 && index + 1 < count
                    ? (long)value + index : (long)(value + index);
            state=(state+cube)^indexed^index;
        }
        byte[] digits=new byte[11];int start=digits.length;
        while(state!=0){digits[--start]=(byte)(state&63);state>>>=6;}
        return java.util.Arrays.copyOfRange(digits,start,digits.length);
    }

    /** Byte payload encoding, verified against the same native ABI as configuration decoding. */
    public static byte[] MyXo(byte[] input) {
        bounded(input);byte[] output=new byte[input.length];
        for(int i=0;i<input.length;i++)output[i]=(byte)(input[i]^AMNS_BYTE_MASK[i%AMNS_BYTE_MASK.length]^i);
        return output;
    }

    public static byte[] md5(byte[] input) {return digest("MD5",input);}
    public static byte[] sha1(byte[] input) {return digest("SHA-1",input);}
    public static byte[] sha256(byte[] input) {return digest("SHA-256",input);}
    private static void bounded(byte[] input) {
        java.util.Objects.requireNonNull(input,"Digest input is null");
        if(input.length>INPUT_LIMIT)throw new IllegalArgumentException("Digest input exceeds limit");
    }
    private static byte[] digest(String algorithm,byte[] input) {
        bounded(input);
        try{return java.security.MessageDigest.getInstance(algorithm).digest(input);}
        catch(java.security.NoSuchAlgorithmException impossible){throw new IllegalStateException("Required digest is unavailable",impossible);}
    }
    public static byte[] hmacSha1(byte[] input,byte[] key) {return hmac("HmacSHA1",input,key);}
    public static byte[] hmacSha256(byte[] input,byte[] key) {return hmac("HmacSHA256",input,key);}
    public static byte[] aesCbcEncrypt(byte[] input, byte[] key, byte[] iv) { return cipher(input,key,java.util.Objects.requireNonNull(iv),true); }
    public static byte[] aesCbcDecrypt(byte[] input, byte[] key, byte[] iv) { return cipher(input,key,java.util.Objects.requireNonNull(iv),false); }
    public static byte[] aesEcbEncrypt(byte[] input, byte[] key) { return cipher(input,key,null,true); }
    public static byte[] aesEcbDecrypt(byte[] input, byte[] key) { return cipher(input,key,null,false); }
    private static byte[] cipher(byte[] input, byte[] key, byte[] iv, boolean encrypt) {
        bounded(input); bounded(key);
        if (iv != null) bounded(iv);
        if (key.length != 16 && key.length != 24 && key.length != 32 || iv != null && iv.length != 16)
            throw new IllegalArgumentException("Invalid AES key or IV length");
        if (!encrypt && (input.length == 0 || input.length % 16 != 0)) return null;
        try {
            var cipher = javax.crypto.Cipher.getInstance(iv == null ? "AES/ECB/PKCS5Padding" : "AES/CBC/PKCS5Padding");
            var keySpec = new javax.crypto.spec.SecretKeySpec(key, "AES");
            if (iv == null) cipher.init(encrypt ? javax.crypto.Cipher.ENCRYPT_MODE : javax.crypto.Cipher.DECRYPT_MODE, keySpec);
            else cipher.init(encrypt ? javax.crypto.Cipher.ENCRYPT_MODE : javax.crypto.Cipher.DECRYPT_MODE, keySpec, new javax.crypto.spec.IvParameterSpec(iv));
            return cipher.doFinal(input);
        } catch (javax.crypto.BadPaddingException | javax.crypto.IllegalBlockSizeException invalidPayload) {
            return null;
        } catch (java.security.GeneralSecurityException unavailable) {
            throw new IllegalStateException("Required AES implementation is unavailable", unavailable);
        }
    }
    private static byte[] hmac(String algorithm,byte[] input,byte[] key) {
        bounded(input);bounded(key);
        try {
            var mac=javax.crypto.Mac.getInstance(algorithm);
            // An empty HMAC key has the same padded block as an all-zero key.
            // SecretKeySpec rejects an empty byte array, so preserve that native case explicitly.
            mac.init(new javax.crypto.spec.SecretKeySpec(key.length==0?new byte[64]:key,algorithm));
            return mac.doFinal(input);
        }catch(java.security.GeneralSecurityException impossible){throw new IllegalStateException("Required HMAC is unavailable",impossible);}
    }

    /** AMNS configuration encoding. The four leading characters are a format prefix. */
    public static byte[] decodeAmnsExt(String value) {
        if (value == null) return null;
        byte[] text = modifiedUtf8(value);
        if (text.length < 6 || (text.length & 1) != 0) return null;
        byte[] output = new byte[(text.length - 4) / 2];
        int previous = 0x6d;
        boolean failed = false;
        for (int i = 0; i < output.length; i++) {
            int high = hex(text[4 + i * 2]), low = hex(text[5 + i * 2]);
            // Preserve the native parser's fail state: subsequent pairs remain zero.
            if (high < 0 || low < 0) failed = true;
            int encoded = failed ? 0 : (high << 4) | low;
            int mixed = (encoded - 41 - 11 * i) & 255;
            int rotated = ((mixed << 3) | (mixed >>> 5)) & 255;
            output[i] = (byte)(previous ^ AMNS_EXT_MASK[i % AMNS_EXT_MASK.length] ^ rotated);
            previous = encoded;
        }
        return output;
    }

    private static int hex(byte value) {
        if (value >= '0' && value <= '9') return value - '0';
        if (value >= 'a' && value <= 'f') return value - 'a' + 10;
        if (value >= 'A' && value <= 'F') return value - 'A' + 10;
        return -1;
    }

    // JNI GetStringUTFChars uses modified UTF-8: NUL and UTF-16 surrogate code
    // units retain their JNI representation instead of the platform default encoding.
    private static byte[] modifiedUtf8(String value) {
        int size = 0;
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            size += c >= 1 && c <= 0x7f ? 1 : c <= 0x7ff ? 2 : 3;
            if (size > INPUT_LIMIT) throw new IllegalArgumentException("Encoded source configuration exceeds limit");
        }
        byte[] bytes = new byte[size];
        int offset = 0;
        for (int i = 0; i < value.length(); i++) {
            char c = value.charAt(i);
            if (c >= 1 && c <= 0x7f) bytes[offset++] = (byte)c;
            else if (c <= 0x7ff) {
                bytes[offset++] = (byte)(0xc0 | (c >> 6)); bytes[offset++] = (byte)(0x80 | (c & 63));
            } else {
                bytes[offset++] = (byte)(0xe0 | (c >> 12)); bytes[offset++] = (byte)(0x80 | ((c >> 6) & 63)); bytes[offset++] = (byte)(0x80 | (c & 63));
            }
        }
        return bytes;
    }
}

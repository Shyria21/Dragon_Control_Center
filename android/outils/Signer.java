import com.android.apksig.ApkSigner;
import com.android.apksig.ApkVerifier;
import java.io.File;
import java.io.FileInputStream;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.security.KeyStore;
import java.security.PrivateKey;
import java.security.cert.X509Certificate;
import java.util.Collections;

// Signs an APK, then checks the result: input, output, keystore, password file.
class Signer {
    public static void main(String[] a) throws Exception {
        char[] pass = new String(Files.readAllBytes(new File(a[3]).toPath()), StandardCharsets.UTF_8).trim().toCharArray();
        KeyStore ks = KeyStore.getInstance("PKCS12");
        try (FileInputStream in = new FileInputStream(a[2])) { ks.load(in, pass); }
        ApkSigner.SignerConfig signer = new ApkSigner.SignerConfig.Builder("dragon", (PrivateKey) ks.getKey("dragon", pass),
                Collections.singletonList((X509Certificate) ks.getCertificate("dragon"))).build();
        new ApkSigner.Builder(Collections.singletonList(signer)).setInputApk(new File(a[0])).setOutputApk(new File(a[1]))
                .setMinSdkVersion(26).setV1SigningEnabled(false).setV2SigningEnabled(true).setV3SigningEnabled(true).build().sign();
        ApkVerifier.Result r = new ApkVerifier.Builder(new File(a[1])).setMinCheckedPlatformVersion(26).build().verify();
        for (Object e : r.getErrors()) System.err.println(e);
        for (Object w : r.getWarnings()) System.out.println("avertissement : " + w);
        System.out.println("signature : " + (r.isVerified() ? "valide" : "INVALIDE") + " (v2 " + r.isVerifiedUsingV2Scheme() + ", v3 " + r.isVerifiedUsingV3Scheme() + ")");
        if (!r.isVerified()) System.exit(1);
    }
}

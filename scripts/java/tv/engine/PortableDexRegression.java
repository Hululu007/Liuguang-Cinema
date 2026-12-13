package tv.engine;

import java.nio.file.*;
import java.nio.*;
import java.security.MessageDigest;
import java.util.*;
import java.util.zip.*;
import javax.crypto.*;
import javax.crypto.spec.*;

/** Pure fixture checks plus an optional user-supplied packed DEX archive. No source credentials are printed. */
public class PortableDexRegression {
    static int checks;
    static void check(boolean ok, String name) { if (!ok) throw new AssertionError(name); checks++; System.out.println("PASS " + name); }
    static Path archive(Path root, byte[] dex, boolean damage) throws Exception {
        byte[] lib=new byte[256], key=new byte[32], iv=new byte[16]; Arrays.fill(key,(byte)23); Arrays.fill(iv,(byte)42);
        lib[0]=0x7f; lib[1]='E';lib[2]='L';lib[3]='F';
        System.arraycopy(key,0,lib,48,32); System.arraycopy(iv,0,lib,80,16);
        byte[] sbox=HexFormat.of().parseHex("637c777bf26b6fc53001672bfed7ab76ca82c97dfa5947f0"); System.arraycopy(sbox,0,lib,128,sbox.length);
        Cipher cipher=Cipher.getInstance("AES/CBC/PKCS5Padding"); cipher.init(Cipher.ENCRYPT_MODE,new SecretKeySpec(key,"AES"),new IvParameterSpec(iv));
        byte[] encrypted=cipher.doFinal(dex); if(damage) encrypted[0]^=1;
        Path zip=Files.createTempFile(root,"envelope-",".zip");
        try(var out=new ZipOutputStream(Files.newOutputStream(zip))) {
            out.putNextEntry(new ZipEntry("assets/hban.fuck"));out.write(encrypted);out.closeEntry();
            out.putNextEntry(new ZipEntry("assets/huaban-x86.so"));out.write(lib);out.closeEntry();
        }
        return zip;
    }
    public static void main(String[] args) throws Exception {
        var mainThread=Thread.currentThread();
        var backgroundFailure=new java.util.concurrent.atomic.AtomicReference<Throwable>();
        Thread.setDefaultUncaughtExceptionHandler((thread,failure)->{
            System.err.println("FAIL uncaught adapter error: "+Bridge.errorResponse("background",failure));
            for(var frame:java.util.Arrays.stream(failure.getStackTrace()).limit(3).toList())System.err.println("FRAME "+frame.getClassName()+"."+frame.getMethodName());
            if(thread==mainThread)System.exit(1); else backgroundFailure.compareAndSet(null,failure);
        });
        Path root=Path.of(args[0]); Files.createDirectories(root); System.setProperty("tv.spider.dataDir",root.resolve("runtime").toString());
        var missing=Bridge.errorResponse("fixture",new RuntimeException(new NoClassDefFoundError("android/provider/Settings$Secure")));
        check(missing.get("errorType").getAsString().equals("NoClassDefFoundError")&&missing.get("errorSymbol").getAsString().equals("android/provider/Settings$Secure"),"Wrapped adapter errors expose a bounded missing-class diagnostic");
        var privateError=Bridge.errorResponse("fixture",new RuntimeException("https://private.invalid/?token=do-not-disclose"));
        check(!privateError.toString().contains("do-not-disclose")&&!privateError.toString().contains("private.invalid"),"Adapter diagnostic never includes exception messages or source credentials");
        var cryptoFailure = new UnsatisfiedLinkError("https://private.invalid/?token=do-not-disclose");
        cryptoFailure.setStackTrace(new StackTraceElement[] { new StackTraceElement("com.github.catvod.spider.MyCrypto", "extDe", null, -2) });
        var cryptoNotice = Bridge.errorResponse("fixture", cryptoFailure);
        check(cryptoNotice.get("errorCode").getAsString().equals("native-crypto-unverified") && !cryptoNotice.toString().contains("do-not-disclose"),
            "Unported cryptography has a specific user-facing reason without exposing arbitrary exception content");
        var missingMethod=Bridge.errorResponse("fixture",new NoSuchMethodError("'void android.view.View.setVisibility(int)'"));
        check(missingMethod.get("errorMember").getAsString().equals("void android.view.View.setVisibility(int)"),"Missing Android methods expose only a validated member signature");
        check(!Bridge.errorResponse("fixture",new NoSuchMethodError("https://private.invalid/?token=do-not-disclose")).toString().contains("private.invalid"),"Malformed linkage diagnostics cannot expose source addresses or tokens");
        Iterable<String> labels=()->java.util.List.of("第一集","第二集").iterator();
        check(android.text.TextUtils.join("#",labels).equals("第一集#第二集"),"Android Iterable join matches the binary contract used by external episode lists");
        check(!android.text.TextUtils.equals("text",null)&&android.text.TextUtils.equals(null,null),"Android text equality handles one-sided null values");
        check(java.util.Arrays.equals(android.text.TextUtils.split("a||","\\|"),new String[]{"a","",""})&&android.text.TextUtils.split("","\\|").length==0,"Android split applies regular expressions and preserves trailing fields");
        check(android.text.TextUtils.class.getMethod("substring",CharSequence.class,int.class,int.class).getReturnType()==String.class,
                "Android substring exposes the SDK String return descriptor");
        check(com.github.catvod.crawler.Spider.safeDns().lookup("localhost").stream().allMatch(java.net.InetAddress::isLoopbackAddress)&&com.github.catvod.crawler.Spider.client()!=null,
                "CatVod host supplies working DNS and HTTP services instead of null stubs");
        String html=android.text.Html.fromHtml("<p>中&amp;文<br>第二行</p><script>not-metadata</script>").toString();
        check(html.contains("中&文\n第二行")&&!html.contains("<")&&!html.contains("not-metadata"),"Android HTML metadata decodes entities and line breaks without including script contents");
        var margins=new android.view.ViewGroup.MarginLayoutParams(10,20);margins.setMargins(1,2,3,4);margins.setMarginStart(5);
        check(margins.getMarginStart()==5&&margins.getMarginEnd()==3&&margins.width==10,"Android layout metadata preserves absolute and relative margins");
        android.view.ViewGroup.MarginLayoutParams frameMargins=new android.widget.FrameLayout.LayoutParams(10,20);
        android.view.ViewGroup.MarginLayoutParams linearMargins=new android.widget.LinearLayout.LayoutParams(10,20,1f);
        frameMargins.setMargins(1,2,3,4);linearMargins.setMarginEnd(6);
        check(frameMargins.leftMargin==1&&linearMargins.getMarginEnd()==6,"Android frame and linear layout parameters preserve the SDK margin hierarchy");
        var context=new DesktopApplication();
        android.app.Dialog dialog=new android.app.AlertDialog.Builder(context).create();
        check(dialog.getContext()==context&&dialog.getWindow()==dialog.getWindow()&&!dialog.isShowing(),
                "AlertDialog preserves the SDK Dialog hierarchy and context without fabricating user interaction");
        var textView=new android.widget.TextView(context);textView.setText("第一集");
        check(textView.getText().toString().equals("第一集")&&textView.length()==3&&
                android.widget.TextView.class.getMethod("getText").getReturnType()==CharSequence.class,
                "Headless text metadata preserves content and the CharSequence binary descriptor");
        android.widget.TextView editableView=new android.widget.EditText(context);editableView.setText("三体");
        check(editableView.getText().toString().equals("三体")&&editableView.length()==2,
                "EditText preserves its SDK TextView hierarchy and virtual text dispatch");
        check(android.widget.TextView.class.isAssignableFrom(android.widget.Button.class)&&
                android.view.View.OnClickListener.class.getMethod("onClick",android.view.View.class).getReturnType()==void.class,
                "Android button and click-listener types resolve without fabricating callback events");
        check(android.view.View.OnFocusChangeListener.class.getMethod("onFocusChange",android.view.View.class,boolean.class).getReturnType()==void.class,
                "Android focus-listener metadata retains the SDK binary signature without simulating user input");
        var progress=new android.widget.ProgressBar(context,null,0);progress.setIndeterminate(false);progress.setMax(100);progress.setProgress(150);
        progress.setMax(50);check(progress.getProgress()==50&&progress.getMax()==50,"Headless progress metadata clamps values when the maximum changes");
        progress.setIndeterminate(true);progress.setProgress(20);progress.setIndeterminate(false);
        check(progress.getProgress()==50,"Indeterminate progress does not fabricate task completion or mutate the stored progress");
        check(android.os.Build.SUPPORTED_ABIS.length==1&&android.os.Build.SUPPORTED_ABIS[0].equals(android.os.Build.CPU_ABI)&&
                (!System.getProperty("os.arch").equals("amd64")||android.os.Build.CPU_ABI.equals("x86_64")),
                "Android ABI metadata reports the actual JVM architecture instead of advertising unavailable ARM execution");
        var wrappedContext=new android.content.ContextWrapper(context);var applicationInfo=wrappedContext.getApplicationInfo();
        check(applicationInfo.packageName.equals(context.getPackageName())&&applicationInfo.dataDir.equals(context.getFilesDir().getAbsolutePath())&&
                applicationInfo.targetSdkVersion==android.os.Build.VERSION.SDK_INT&&applicationInfo.nativeLibraryDir==null,
                "Wrapped application metadata describes its own profile and compatibility SDK without fabricating native libraries or a foreign package");
        check(applicationInfo.loadLabel(context.getPackageManager()).equals(applicationInfo.name),"Unlocalized application metadata falls back to its own declared name");
        applicationInfo.nonLocalizedLabel="流光影院";
        check(context.getPackageManager().getApplicationLabel(applicationInfo).equals("流光影院"),"Declared application labels are preserved without substituting another app's identity");
        var selector=new android.graphics.drawable.StateListDrawable();var active=new android.graphics.drawable.ColorDrawable(1);
        var absent=new android.graphics.drawable.ColorDrawable(2);var fallback=new android.graphics.drawable.ColorDrawable(3);
        int[] positive={1};selector.addState(positive,active);positive[0]=9;selector.addState(new int[]{-2},absent);selector.addState(new int[0],fallback);
        selector.setState(new int[]{1,2});check(selector.getCurrent()==active,"State selectors preserve required-state matching and copy caller-owned specifications");
        selector.setState(new int[]{2});check(selector.getCurrent()==fallback,"State selectors honor negative conditions before their wildcard fallback");
        selector.setState(new int[0]);check(selector.getCurrent()==absent,"State selectors preserve absent-state metadata without manufacturing UI events");
        var group=new android.widget.RadioGroup(context);var first=new android.widget.RadioButton(context);var second=new android.widget.RadioButton(context);
        group.addView(first);group.addView(second);var choices=new java.util.concurrent.atomic.AtomicInteger();
        group.setOnCheckedChangeListener((sender,id)->choices.incrementAndGet());
        check(android.widget.Checkable.class.isAssignableFrom(android.widget.RadioButton.class)&&group instanceof android.widget.LinearLayout,
                "Radio choices retain the SDK checkable, button and linear-layout hierarchy");
        check(!first.isChecked()&&!second.isChecked()&&group.getCheckedRadioButtonId()==android.view.View.NO_ID&&choices.get()==0,
                "Creating choices and registering listeners does not invent a checked state or a user event");
        first.setChecked(true);second.setChecked(true);
        check(!first.isChecked()&&second.isChecked()&&group.getCheckedRadioButtonId()==second.getId()&&choices.get()==2,
                "Explicit child selection updates the group and clears the previous radio choice");
        group.check(first.getId());group.check(first.getId());first.toggle();
        check(first.isChecked()&&!second.isChecked()&&choices.get()==3,
                "Group selection preserves exclusivity and does not toggle an already selected radio choice off");
        group.clearCheck();check(!first.isChecked()&&!second.isChecked()&&group.getCheckedRadioButtonId()==-1&&choices.get()==4,
                "Explicit group clearing removes its selection without recursive callbacks");
        var rootView=new android.widget.LinearLayout(context);rootView.addView(group);first.setTag("choice");
        var firstLayout=new android.widget.LinearLayout.LayoutParams(50,30);first.setLayoutParams(firstLayout);
        check(first.getParent()==group&&group.getParent()==rootView&&rootView.findViewById(first.getId())==first&&
                rootView.findViewWithTag("choice")==first&&first.getLayoutParams()==firstLayout&&first.getContext()==context,
                "Nested widget metadata preserves parent, identity, tag, layout parameters and the source context");
        boolean duplicateParent=false;try{rootView.addView(first);}catch(IllegalStateException expected){duplicateParent=true;}
        check(duplicateParent&&rootView.getChildCount()==1&&group.getChildCount()==2,
                "A failed second-parent attachment leaves the existing widget tree unchanged");
        boolean cycle=false;try{group.addView(rootView);}catch(IllegalArgumentException expected){cycle=true;}
        check(cycle&&rootView.getParent()==null&&group.getChildCount()==2,"Cyclic widget attachment is rejected before tree mutation");
        group.removeView(first);check(first.getParent()==null&&rootView.findViewById(first.getId())==null&&group.indexOfChild(second)==0,
                "Removing a widget detaches its parent and removes it from recursive lookup");
        var checkbox=new android.widget.CheckBox(context);var checkboxChanges=new java.util.concurrent.atomic.AtomicInteger();
        checkbox.setOnCheckedChangeListener((sender,value)->{checkboxChanges.incrementAndGet();sender.setChecked(false);});
        checkbox.setChecked(true);checkbox.setChecked(true);
        check(!checkbox.isChecked()&&checkboxChanges.get()==2,"Reentrant explicit checkbox updates preserve final state without recursive user events");
        byte[] dex=new byte[112];System.arraycopy(new byte[]{'d','e','x','\n','0','3','5',0},0,dex,0,8);
        var header=ByteBuffer.wrap(dex).order(ByteOrder.LITTLE_ENDIAN);header.putInt(32,dex.length);header.putInt(36,112);header.putInt(40,0x12345678);
        var sha=MessageDigest.getInstance("SHA-1");sha.update(dex,32,dex.length-32);System.arraycopy(sha.digest(),0,dex,12,20);
        var adler=new Adler32();adler.update(dex,12,dex.length-12);header.putInt(8,(int)adler.getValue());
        check(PortableDexUnpacker.validDex(dex),"DEX fixture integrity");
        try(var zip=new ZipFile(archive(root,dex,false).toFile())) {check(Arrays.equals(dex,PortableDexUnpacker.unpack(zip)),"Portable AES envelope decodes without executing SO");}
        boolean rejected=false;try(var zip=new ZipFile(archive(root,dex,true).toFile())){PortableDexUnpacker.unpack(zip);}catch(java.io.IOException expected){rejected=true;}
        check(rejected,"Damaged ciphertext is rejected"); dex[40]^=1;check(!PortableDexUnpacker.validDex(dex),"Damaged DEX signature is rejected");
        var viewport=(android.view.WindowManager)new DesktopApplication().getSystemService("window"); var point=new android.graphics.Point();viewport.getDefaultDisplay().getSize(point);
        check(point.x==1280&&point.y==720,"Headless Android catalog viewport");
        if(args.length>1) {
            try(var zip=new ZipFile(args[1])) {check(PortableDexUnpacker.validDex(PortableDexUnpacker.unpack(zip)),"User reference payload passes full DEX integrity");}
            var loader=new ExternalJarLoader(new DesktopApplication());
            var spider=loader.createSpider(Path.of(args[1]).toUri().toString(),"csp_FirstAidCAT");spider.init(new DesktopApplication(),"");
            var loaderField=spider.getClass().getDeclaredField("classLoader");loaderField.setAccessible(true);
            var externalHttp=Class.forName("com.github.catvod.spider.merge.S.b",true,(ClassLoader)loaderField.get(spider));
            check(externalHttp.getMethod("c").invoke(null)!=null,"Actual packed reference HTTP builder initializes without a missing host DNS service");
            check(spider.homeContent(false).contains("list"),"Packed reference loads CAT alias and executes catalog serialization");
            Path cache=root.resolve("runtime/jar-cache/jvm");boolean casePair=false;
            try(var jars=Files.list(cache)) {for(Path p:jars.filter(f->f.toString().contains("-portable-v10-")&&f.toString().endsWith(".jar")).toList()) try(var zip=new ZipFile(p.toFile())) {
                casePair=zip.getEntry("com/github/catvod/spider/merge/P0/e.class")!=null&&zip.getEntry("com/github/catvod/spider/merge/p0/e.class")!=null;
            }}
            check(casePair,"Actual loader preserves both case-sensitive class names on Windows");
        }
        if(backgroundFailure.get()!=null)throw new AssertionError("Background compatibility failure");
        System.out.println(checks+" Java checks passed");
        System.exit(0);
    }
}

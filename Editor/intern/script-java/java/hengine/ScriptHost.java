package hengine;

import java.io.ByteArrayOutputStream;
import java.io.OutputStream;
import java.io.PrintStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Modifier;
import java.net.URI;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Objects;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import javax.tools.Diagnostic;
import javax.tools.DiagnosticCollector;
import javax.tools.FileObject;
import javax.tools.ForwardingJavaFileManager;
import javax.tools.JavaCompiler;
import javax.tools.JavaFileManager;
import javax.tools.JavaFileObject;
import javax.tools.SimpleJavaFileObject;
import javax.tools.StandardJavaFileManager;
import javax.tools.ToolProvider;

/**
 * The Java script runtime's managed half, called by HENGINEScriptJava.dll (JNI) for HzScriptRuntime: javac (javax.tools)
 * compiles each script in memory with debug info (runtime errors name the script's line), each compile gets its own class
 * loader (hot reload and Stop let the old code go). Errors come back as "line\nmessage" ("" = ok).
 */
final class ScriptHost {
    private ScriptHost() {}

    // scripts see these without writing them; on the script's first line, so line numbers stay the script's own
    private static final String PRELUDE = "import hengine.*; import static hengine.Debug.log; ";

    static {
        Locale.setDefault(Locale.ROOT);   // "1.5", never "1,5"
        System.setOut(new PrintStream(new ConsoleStream(), true, StandardCharsets.UTF_8));
        System.setErr(new PrintStream(new ConsoleStream(), true, StandardCharsets.UTF_8));
    }

    /** System.out / System.err from scripts: one Console line per printed line. */
    private static final class ConsoleStream extends OutputStream {
        private final ByteArrayOutputStream line = new ByteArrayOutputStream();
        @Override public synchronized void write(int b) {
            if (b == '\n') flushLine();
            else if (b != '\r') line.write(b);
        }
        @Override public synchronized void flush() { if (line.size() > 0) flushLine(); }
        private void flushLine() {
            Native.log(Debug.TAG.get(), line.toString(StandardCharsets.UTF_8));
            line.reset();
        }
    }

    static final class Compiled {
        String key, file;
        Class<? extends Script> type;
        int refs;   // live instances using it
    }

    static final class Instance {
        String eid, asset, tag;
        Compiled script;
        Script obj;
        Map<String, Object> init;   // the fields as the constructor left them (hot reload compares to these)
    }

    private static final Map<String, Compiled> CACHE = new HashMap<>();

    static String version() {
        return "Java " + System.getProperty("java.version") + " (" + System.getProperty("java.vm.name") + ")";
    }

    // ── what HzScriptRuntime calls ──

    static String check(String asset, String source) {
        try {
            Object r = compile(asset, source);
            if (r instanceof String err) return err;
            releaseIfUnused((Compiled) r);
            return "";
        } catch (Throwable t) {
            return "0\n" + describe(t);
        }
    }

    /** An Instance, or an error string. */
    static Object create(String eid, String asset, String tag, String source) {
        try {
            Instance inst = new Instance();
            inst.eid = eid;
            inst.asset = asset;
            inst.tag = tag;
            String err = instantiate(inst, source);
            if (err != null) return err;
            inst.init = fields(inst.obj);
            return inst;
        } catch (Throwable t) {
            return "0\n" + describe(t);
        }
    }

    /** what: 0 start, 1 update. */
    static String call(Object handle, int what, float dt) {
        Instance inst = (Instance) handle;
        String prev = Debug.TAG.get();
        Debug.TAG.set(inst.tag);
        try {
            if (what == 0) inst.obj.onStart();
            else inst.obj.onUpdate(dt);
            return "";
        } catch (Throwable t) {
            return lineOf(t, inst.script.file) + "\n" + describe(t);
        } finally {
            Debug.TAG.set(prev);
        }
    }

    // Hot reload: the new code, the state the script built up. Fields it changed while running keep their values; fields it still
    // holds at their original value take the edited value; objects and collections (state it builds in place) always carry over.
    static String reload(Object handle, String source) {
        Instance inst = (Instance) handle;
        try {
            Instance fresh = new Instance();
            fresh.eid = inst.eid;
            fresh.asset = inst.asset;
            fresh.tag = inst.tag;
            String err = instantiate(fresh, source);
            if (err != null) return err;
            Map<String, Object> freshInit = fields(fresh.obj);
            Map<String, Field> oldFields = new HashMap<>();
            for (Field f : fieldList(inst.obj.getClass())) oldFields.putIfAbsent(f.getName(), f);
            for (Field f : fieldList(fresh.obj.getClass())) {
                Field old = oldFields.get(f.getName());
                if (old == null || old.getType() != f.getType()) continue;   // a type the script itself declared changed identity
                Object value = old.get(inst.obj);
                boolean plain = f.getType().isPrimitive() || f.getType() == String.class || Number.class.isAssignableFrom(f.getType())
                        || f.getType() == Boolean.class || f.getType() == Character.class;
                if (!plain || !Objects.equals(value, inst.init.get(f.getName()))) f.set(fresh.obj, value);
            }
            release(inst.script);
            inst.script = fresh.script;
            inst.obj = fresh.obj;
            inst.init = freshInit;
            String prev = Debug.TAG.get();
            Debug.TAG.set(inst.tag);
            try {
                inst.obj.onReload();
            } catch (Throwable t) {
                Native.log(inst.tag, "onReload: " + describe(t));
            } finally {
                Debug.TAG.set(prev);
            }
            return "";
        } catch (Throwable t) {
            return "0\n" + describe(t);
        }
    }

    static void destroy(Object handle) {
        if (handle instanceof Instance inst && inst.script != null) release(inst.script);
    }

    // ── compiling ──

    private static String safeName(String asset) {
        String s = asset.replaceAll("[^A-Za-z0-9_]", "");
        return s.isEmpty() || Character.isDigit(s.charAt(0)) ? "Script" + s : s;
    }

    private static final Pattern CLASS = Pattern.compile("class\\s+(\\w+)\\s+extends\\s+(?:hengine\\.)?Script\\b");

    /** The script's Script class: the one named like the asset, else the first. */
    private static String findClass(String source, String asset) {
        Matcher m = CLASS.matcher(source);
        String first = null;
        while (m.find()) {
            if (m.group(1).equals(safeName(asset))) return m.group(1);
            if (first == null) first = m.group(1);
        }
        return first;
    }

    /** A Compiled, or "line\nmessage". */
    private static Object compile(String asset, String source) throws Exception {
        String key = asset + "\u0000" + source;
        synchronized (CACHE) {
            Compiled hit = CACHE.get(key);
            if (hit != null) return hit;
        }
        String cls = findClass(source, asset);
        if (cls == null)
            return "0\n'" + asset + "' has no class extending Script (public class " + safeName(asset) + " extends Script { ... })";
        JavaCompiler javac = ToolProvider.getSystemJavaCompiler();
        if (javac == null) return "0\nJava scripts need a JDK (with javac), not only a Java runtime";

        String file = cls + ".java";
        JavaFileObject src = new SimpleJavaFileObject(URI.create("string:///" + file), JavaFileObject.Kind.SOURCE) {
            @Override public CharSequence getCharContent(boolean ignoreEncodingErrors) { return PRELUDE + source; }
        };
        Map<String, byte[]> classes = new HashMap<>();
        StandardJavaFileManager std = javac.getStandardFileManager(null, Locale.ROOT, StandardCharsets.UTF_8);
        JavaFileManager files = new ForwardingJavaFileManager<>(std) {
            @Override
            public JavaFileObject getJavaFileForOutput(Location location, String className, JavaFileObject.Kind kind, FileObject sibling) {
                return new SimpleJavaFileObject(URI.create("mem:///" + className.replace('.', '/') + kind.extension), kind) {
                    @Override public OutputStream openOutputStream() {
                        return new ByteArrayOutputStream() {
                            @Override public void close() { classes.put(className, toByteArray()); }
                        };
                    }
                };
            }
        };
        DiagnosticCollector<JavaFileObject> diags = new DiagnosticCollector<>();
        List<String> options = new ArrayList<>(List.of("-g", "-proc:none", "-nowarn", "-encoding", "UTF-8",
                "-classpath", System.getProperty("java.class.path")));
        boolean ok = javac.getTask(null, files, diags, options, null, List.of(src)).call();
        files.close();
        if (!ok) {
            for (Diagnostic<? extends JavaFileObject> d : diags.getDiagnostics()) {
                if (d.getKind() != Diagnostic.Kind.ERROR) continue;
                long line = d.getLineNumber();
                return (line > 0 ? line : 0) + "\n" + d.getMessage(Locale.ROOT).replace("\r", "").replace("\n", " | ");
            }
            return "0\nthe Java compiler failed";
        }
        ClassLoader loader = new ClassLoader(ScriptHost.class.getClassLoader()) {
            @Override protected Class<?> findClass(String name) throws ClassNotFoundException {
                byte[] b = classes.get(name);
                if (b == null) throw new ClassNotFoundException(name);
                return defineClass(name, b, 0, b.length);
            }
        };
        Class<?> type = loader.loadClass(cls);
        if (!Script.class.isAssignableFrom(type) || Modifier.isAbstract(type.getModifiers()))
            return "0\n'" + cls + "' must be a concrete class extending Script";
        Compiled c = new Compiled();
        c.key = key;
        c.file = file;
        c.type = type.asSubclass(Script.class);
        synchronized (CACHE) {
            Compiled raced = CACHE.get(key);
            if (raced != null) return raced;
            CACHE.put(key, c);
        }
        return c;
    }

    private static void release(Compiled c) {
        c.refs--;
        releaseIfUnused(c);
    }

    private static void releaseIfUnused(Compiled c) {
        if (c.refs > 0) return;
        synchronized (CACHE) {
            if (CACHE.get(c.key) == c) CACHE.remove(c.key);   // its class loader goes with the last reference
        }
    }

    /** Makes the script's object; null, or the error. */
    private static String instantiate(Instance inst, String source) throws Exception {
        Object r = compile(inst.asset, source);
        if (r instanceof String err) return err;
        Compiled c = (Compiled) r;
        c.refs++;
        String prev = Debug.TAG.get();
        Debug.TAG.set(inst.tag);
        try {
            Constructor<? extends Script> ctor = c.type.getDeclaredConstructor();
            ctor.setAccessible(true);
            Script obj = ctor.newInstance();
            obj.entity = new Entity(inst.eid);
            inst.obj = obj;
            inst.script = c;
            return null;
        } catch (Throwable t) {
            release(c);
            Throwable cause = t instanceof InvocationTargetException ite && ite.getCause() != null ? ite.getCause() : t;
            return lineOf(cause, c.file) + "\n" + describe(cause);
        } finally {
            Debug.TAG.set(prev);
        }
    }

    // the script's own fields, base classes up to Script
    private static List<Field> fieldList(Class<?> t) {
        List<Field> out = new ArrayList<>();
        for (; t != null && t != Script.class; t = t.getSuperclass())
            for (Field f : t.getDeclaredFields()) {
                int m = f.getModifiers();
                if (Modifier.isStatic(m) || Modifier.isFinal(m) || f.isSynthetic()) continue;
                f.setAccessible(true);
                out.add(f);
            }
        return out;
    }

    private static Map<String, Object> fields(Script obj) throws IllegalAccessException {
        Map<String, Object> m = new HashMap<>();
        for (Field f : fieldList(obj.getClass())) m.putIfAbsent(f.getName(), f.get(obj));
        return m;
    }

    private static String describe(Throwable t) {
        String msg = t.getMessage();
        return t.getClass().getSimpleName() + (msg != null ? ": " + msg : "");
    }

    // the innermost line of the user's script in the stack (not the runtime's frames)
    private static int lineOf(Throwable t, String file) {
        for (StackTraceElement e : t.getStackTrace())
            if (file.equals(e.getFileName()) && e.getLineNumber() > 0) return e.getLineNumber();
        return 0;
    }
}

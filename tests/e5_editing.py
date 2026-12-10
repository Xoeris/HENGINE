# E5 editing check: drives HENGINECore over IPC like the Editor does (click-select, mesh upload, gizmo drag, remove, orbit).
# Usage: python3 tests/e5_editing.py Editor/app/Bridge/Binaries/linux-x64/HENGINECore   (HENGINE_RENDERER=native by default;
# HENGINE_RENDERER=hengine runs the same checks against the hybrid mode, where HENGINEViewport edits)
import json, math, mmap, os, struct, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 800, 600
shm = f"/dev/shm/hzvp-e5-{os.getpid()}"
env = dict(os.environ, HENGINE_RENDERER=os.environ.get("HENGINE_RENDERER", "native"))
p = subprocess.Popen([core], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, env=env,
                     cwd=os.path.dirname(core), text=True)
msgs, lock = [], threading.Lock()
def reader():
    for line in p.stdout:
        with lock: msgs.append(line.rstrip())
threading.Thread(target=reader, daemon=True).start()
def send(o): p.stdin.write(json.dumps(o) + "\n"); p.stdin.flush()
def wait_msg(pred, t=3.0):
    end = time.time() + t
    while time.time() < end:
        with lock:
            for i, m in enumerate(msgs):
                try: j = json.loads(m)
                except Exception: continue
                if pred(j): del msgs[:i + 1]; return j
        time.sleep(0.02)
    return None
def clear():
    time.sleep(0.15)
    with lock: msgs.clear()

# camera math of NativeState (yaw 35, pitch 22, dist 6.5, target (0,0.4,0), fov 45)
def sub(a, b): return [a[i] - b[i] for i in range(3)]
def cross(a, b): return [a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]]
def dot(a, b): return sum(a[i]*b[i] for i in range(3))
def norm(a): l = math.sqrt(dot(a, a)); return [x / l for x in a]
yaw, pitch, dist, fov, tgt = 35.0, 22.0, 6.5, 45.0, [0, 0.4, 0]
d2r = math.pi / 180
eye = [tgt[0] + dist*math.cos(pitch*d2r)*math.sin(yaw*d2r), tgt[1] + dist*math.sin(pitch*d2r), tgt[2] + dist*math.cos(pitch*d2r)*math.cos(yaw*d2r)]
f = norm(sub(tgt, eye)); r = [math.cos(yaw*d2r), 0, -math.sin(yaw*d2r)]; u = cross(r, f)
def project(pnt):
    v = sub(pnt, eye); z = dot(v, f); t = math.tan(fov*d2r/2); a = W / H
    return ((dot(v, r)/z/(t*a)) * 0.5 + 0.5) * W, (1 - ((dot(v, u)/z/t) * 0.5 + 0.5)) * H

ok = True
def check(name, cond, extra=""):
    global ok
    ok &= bool(cond)
    print(("PASS " if cond else "FAIL ") + name + (f"  ({extra})" if extra else ""))

send({"type": "ipc_hello", "protocol": 1})
send({"type": "ipc_attach_viewport", "offscreen": True, "shm": shm, "width": W, "height": H})
t0 = time.time()
while not os.path.exists(shm) or os.path.getsize(shm) < 32:
    if time.time() - t0 > 15: print("no shm"); p.kill(); sys.exit(1)
    time.sleep(0.05)
time.sleep(1.5)
clear()

def frame():
    fd = open(shm, "rb"); m = mmap.mmap(fd.fileno(), 0, access=mmap.ACCESS_READ)
    fw, fh, slot = struct.unpack_from("<III", m, 8); off = 32 + slot*fw*fh*4
    px = bytes(m[off:off + fw*fh*4]); m.close(); fd.close(); return fw, fh, px
def pixel(px, x, y): o = (int(y)*W + int(x))*4; return px[o:o+3]

# 1. click on the default cube selects it; click on the sky clears
cx, cy = project([0, 0.5, 0])
send({"type": "ipc_left_mouse_down", "x": cx, "y": cy}); send({"type": "ipc_left_mouse_up", "x": cx, "y": cy})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("click on cube selects CubeNode", j and j.get("entity_id") == "CubeNode", j)
clear(); send({"type": "ipc_left_mouse_down", "x": 20, "y": 20}); send({"type": "ipc_left_mouse_up", "x": 20, "y": 20})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("click on empty sky selects nothing", j and j.get("entity_id", "") in ("", None), j)

# 2. mesh upload: a 1x1x1 box at x=2.5 (new entity) becomes visible and pickable
mx = 2.5
box = [[x, y, z] for x in (-0.5, 0.5) for y in (-0.5, 0.5) for z in (-0.5, 0.5)]
faces = [0,1,3, 0,3,2, 4,6,7, 4,7,5, 0,4,5, 0,5,1, 2,3,7, 2,7,6, 0,2,6, 0,6,4, 1,5,7, 1,7,3]
bx, by = project([mx, 0.5, 0])
_, _, before = frame()
clear()
send({"type": "ipc_set_mesh", "entity_id": "TestBox", "verts": [c for v in box for c in v], "faces": faces})
send({"type": "ipc_set_transform", "entity_id": "TestBox", "px": mx, "py": 0.5, "pz": 0, "rx": 0, "ry": 0, "rz": 0, "sx": 1, "sy": 1, "sz": 1})
time.sleep(0.5)
with lock: ignored = [m for m in msgs if "ignored" in m]
check("ipc_set_mesh accepted (no 'ignored' log)", not ignored, ignored[:1])
_, _, after = frame()
check("new mesh changes the pixels where it is", pixel(before, bx, by) != pixel(after, bx, by), f"{pixel(before,bx,by).hex()} -> {pixel(after,bx,by).hex()}")
clear()
send({"type": "ipc_left_mouse_down", "x": bx, "y": by}); send({"type": "ipc_left_mouse_up", "x": bx, "y": by})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("click on uploaded mesh selects it", j and j.get("entity_id") == "TestBox", j)

# 3. gizmo drag along X moves it; Esc / cancel during a keyboard move restores
send({"type": "ipc_gizmo_mode", "mode": "move"})
gl = max(0.9, 0.18 * math.dist(eye, [mx, 0.5, 0]))
hx, hy = project([mx + gl * 0.6, 0.5, 0])
ox, oy = project([mx, 0.5, 0]); ex, ey = project([mx + 1, 0.5, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": hx, "y": hy})
j = wait_msg(lambda j: j.get("type") == "gizmo_status")
check("press on the X handle starts a gizmo drag", j and "Drag" in j.get("status", ""), j)
send({"type": "ipc_left_mouse_move", "x": hx + (ex - ox), "y": hy + (ey - oy)})  # one world unit along X on screen
send({"type": "ipc_left_mouse_up", "x": hx + (ex - ox), "y": hy + (ey - oy)})
j = None
end = time.time() + 2
while time.time() < end:
    k = wait_msg(lambda j: j.get("type") == "transform_update" and j.get("entity_id") == "TestBox", 0.3)
    if k: j = k
    elif j: break
check("drag moves it +1 along X only", j and abs(j["px"] - (mx + 1)) < 0.02 and abs(j["py"] - 0.5) < 1e-4 and abs(j["pz"]) < 1e-4, j)

# 4. remove: gone from picking
clear()
send({"type": "ipc_remove_entity", "data": {"entity_id": "TestBox"}})
time.sleep(0.3)
nx, ny = project([mx + 1, 0.5, 0])
send({"type": "ipc_gizmo_mode", "mode": "none"})
clear(); send({"type": "ipc_left_mouse_down", "x": nx, "y": ny}); send({"type": "ipc_left_mouse_up", "x": nx, "y": ny})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("removed mesh is no longer pickable", j and j.get("entity_id", "") != "TestBox", j)

# 5. navigation: orbit changes the view (frame differs)
_, _, a = frame()
send({"type": "ipc_mouse_rotate", "dx": 80, "dy": 0}); time.sleep(0.4)
_, _, b = frame()
check("orbit changes the frame", a != b)

p.stdin.close(); time.sleep(0.2); p.kill()
with lock: log = [m for m in msgs if "HRENDER" in m]
for l in log[:3]: print("  log:", l[:160])
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)

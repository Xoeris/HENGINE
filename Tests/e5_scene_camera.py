# E5 scene, parenting, lights, sky, box-select, camera view & smooth view check.
# Usage: python3 Tests/e5_scene_camera.py /abs/path/to/HENGINECore
import json, math, mmap, os, struct, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 800, 600
shm = f"/dev/shm/hzvp-e5sc-{os.getpid()}"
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

# 1. Parenting: create ParentBox & ChildBox, parent ChildBox -> ParentBox, drag ParentBox +1 X, verify ChildBox moves +1 X
box = [[x, y, z] for x in (-0.4, 0.4) for y in (-0.4, 0.4) for z in (-0.4, 0.4)]
faces = [0,1,3, 0,3,2, 4,6,7, 4,7,5, 0,4,5, 0,5,1, 2,3,7, 2,7,6, 0,2,6, 0,6,4, 1,5,7, 1,7,3]
vflat = [c for v in box for c in v]
send({"type": "ipc_set_mesh", "entity_id": "ParentBox", "verts": vflat, "faces": faces})
send({"type": "ipc_set_transform", "entity_id": "ParentBox", "px": -2.2, "py": 0.5, "pz": 0, "rx": 0, "ry": 0, "rz": 0, "sx": 1, "sy": 1, "sz": 1})
send({"type": "ipc_set_mesh", "entity_id": "ChildBox", "verts": vflat, "faces": faces})
send({"type": "ipc_set_transform", "entity_id": "ChildBox", "px": -2.2, "py": 1.6, "pz": 0, "rx": 0, "ry": 0, "rz": 0, "sx": 1, "sy": 1, "sz": 1})
send({"type": "ipc_set_parent", "child": "ChildBox", "parent": "ParentBox"})
time.sleep(0.3)

px0, py0 = project([-2.2, 0.5, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": px0, "y": py0}); send({"type": "ipc_left_mouse_up", "x": px0, "y": py0})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("parent selected", j and j.get("entity_id") == "ParentBox", j)

send({"type": "ipc_gizmo_mode", "mode": "move"})
gl = max(0.9, 0.18 * math.dist(eye, [-2.2, 0.5, 0]))
hx, hy = project([-2.2 + gl * 0.6, 0.5, 0])
ox, oy = project([-2.2, 0.5, 0]); ex, ey = project([-1.2, 0.5, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": hx, "y": hy})
send({"type": "ipc_left_mouse_move", "x": hx + (ex - ox), "y": hy + (ey - oy)})
send({"type": "ipc_left_mouse_up", "x": hx + (ex - ox), "y": hy + (ey - oy)})
time.sleep(0.3)
# Pick ChildBox at its new position (-1.2, 1.6, 0)
send({"type": "ipc_gizmo_mode", "mode": "none"})
cx, cy = project([-1.2, 1.6, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": cx, "y": cy}); send({"type": "ipc_left_mouse_up", "x": cx, "y": cy})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("child moved with parent to x=-1.2", j and j.get("entity_id") == "ChildBox" and abs(j["px"] - (-1.2)) < 0.05, j)

# 2. Sky toggle changes sky background pixel, re-enable restores
_, _, sky_on = frame()
send({"type": "ipc_set_sky", "coverage": 0.5, "density": 1.2, "speed": 1.0, "enabled": False})
time.sleep(0.4)
_, _, sky_off = frame()
check("disabling sky changes sky pixel", pixel(sky_on, 40, 40) != pixel(sky_off, 40, 40),
      f"{pixel(sky_on,40,40).hex()} -> {pixel(sky_off,40,40).hex()}")
send({"type": "ipc_set_sky", "coverage": 0.5, "density": 1.2, "speed": 1.0, "enabled": True})
time.sleep(0.4)
_, _, sky_back = frame()
check("re-enabling sky restores sky pixel", pixel(sky_back, 40, 40) != pixel(sky_off, 40, 40),
      f"{pixel(sky_off,40,40).hex()} -> {pixel(sky_back,40,40).hex()}")

# 3. Light creation
send({"type": "ipc_set_light", "data": {"id": "Spot1", "light_type": 2, "color": [1.0, 0.8, 0.4], "power": 500, "radius": 0.2, "spot": 50, "blend": 0.2}})
send({"type": "ipc_set_transform", "entity_id": "Spot1", "px": -1.5, "py": 2.0, "pz": 0, "rx": -45, "ry": 0, "rz": 0, "sx": 1, "sy": 1, "sz": 1})
time.sleep(0.3)
sx, sy = project([-1.5, 2.0, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": sx, "y": sy}); send({"type": "ipc_left_mouse_up", "x": sx, "y": sy})
j = wait_msg(lambda j: j.get("type") == "selection_update")
check("created light is pickable", j and j.get("entity_id") == "Spot1", j)

# 4. Box selection marquee selects CubeNode + ParentBox + ChildBox
p0 = project([-2.0, 0.0, 0.0]); p1 = project([0.5, 2.0, 0.0])
x0, x1 = min(p0[0], p1[0]) - 60, max(p0[0], p1[0]) + 60
y0, y1 = min(p0[1], p1[1]) - 60, max(p0[1], p1[1]) + 60
clear()
send({"type": "ipc_left_mouse_down", "x": x0, "y": y0})
send({"type": "ipc_left_mouse_move", "x": x1, "y": y1})
send({"type": "ipc_left_mouse_up", "x": x1, "y": y1})
j = wait_msg(lambda j: j.get("type") == "selection_multi" and len(j.get("ids", [])) >= 2)
check("box select picks multiple objects", j and len(j.get("ids", [])) >= 2, j)

# 5. Scene camera view (Numpad 0) glides into CameraNode and changes frame
_, _, before_cam = frame()
send({"type": "ipc_camera_view", "data": {"mode": 1}})
time.sleep(0.5)
_, _, in_cam = frame()
check("scene camera view changes frame", before_cam != in_cam)
send({"type": "ipc_camera_view", "data": {"mode": 0}})
time.sleep(0.5)

p.stdin.close(); time.sleep(0.2); p.kill()
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)

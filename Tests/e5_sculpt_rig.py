# E5 Sculpt, Weight Paint & Skinning check: drives HENGINECore over IPC in native & hybrid modes.
# Usage: python3 Tests/e5_sculpt_rig.py /abs/path/to/HENGINECore
import json, math, mmap, os, struct, subprocess, sys, threading, time

core = sys.argv[1]
W, H = 800, 600
shm = f"/dev/shm/hzvp-e5scu-{os.getpid()}"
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
time.sleep(1.0)
clear()

def frame():
    fd = open(shm, "rb"); m = mmap.mmap(fd.fileno(), 0, access=mmap.ACCESS_READ)
    fw, fh, slot = struct.unpack_from("<III", m, 8); off = 32 + slot*fw*fh*4
    px = bytes(m[off:off + fw*fh*4]); m.close(); fd.close(); return fw, fh, px

# 1. Select CubeNode, enable Sculpt Mode (Draw brush, large radius)
send({"type": "ipc_select_entity", "entity_id": "CubeNode"})
clear()
send({"type": "ipc_set_sculpt", "enabled": True, "brush": "draw", "radius": 1.2, "strength": 0.8})
time.sleep(0.2)
with lock: ignored = [m for m in msgs if "ignored" in m]
check("ipc_set_sculpt accepted (no 'ignored' log)", not ignored, ignored[:1])

# 2. Sculpt stroke on CubeNode center deforms vertices and emits mesh_sculpted
cx, cy = project([0, 0.5, 0])
clear()
send({"type": "ipc_left_mouse_down", "x": cx, "y": cy})
send({"type": "ipc_left_mouse_move", "x": cx + 10, "y": cy - 5})
send({"type": "ipc_left_mouse_up", "x": cx + 10, "y": cy - 5})
j = wait_msg(lambda j: j.get("type") == "mesh_sculpted")
moved = j and any(abs(abs(v) - 0.5) > 1e-3 for v in j.get("verts", []))
check("sculpt stroke deforms CubeNode and emits mesh_sculpted", bool(moved),
      f"v0={j['verts'][:3]}" if j and "verts" in j else j)

# 3. Weight paint mask stroke emits weights_painted
send({"type": "ipc_weight_mode", "on": True})
send({"type": "ipc_set_sculpt", "enabled": True, "brush": "mask", "radius": 1.5, "strength": 1.0})
clear()
send({"type": "ipc_left_mouse_down", "x": cx, "y": cy})
send({"type": "ipc_left_mouse_up", "x": cx, "y": cy})
j = wait_msg(lambda j: j.get("type") == "weights_painted")
painted = j and any(w > 0.01 for w in j.get("values", []))
check("weight paint stroke emits weights_painted", bool(painted),
      f"max_w={max(j['values']) if j and j.get('values') else 0:.3f}")
send({"type": "ipc_set_sculpt", "enabled": False})
send({"type": "ipc_weight_mode", "on": False})

# 4. Skinning & Pose: attach 1 bone to all 8 verts, pose translates +2.0 X -> frame changes
idx4 = [0, 0, 0, 0] * 8
w4 = [1.0, 0.0, 0.0, 0.0] * 8
send({"type": "ipc_set_skin", "entity_id": "CubeNode", "idx": idx4, "weights": w4})
time.sleep(0.2)
_, _, before_pose = frame()
# Row-major 4x4 translation (+2, 0, 0)
mat = [1,0,0,0,  0,1,0,0,  0,0,1,0,  2,0,0,1]
send({"type": "ipc_set_pose", "entity_id": "CubeNode", "mats": mat})
time.sleep(0.4)
_, _, after_pose = frame()
check("skinning pose deforms mesh and changes frame", before_pose != after_pose)

p.stdin.close(); time.sleep(0.2); p.kill()
try: os.unlink(shm)
except OSError: pass
print("ALL PASS" if ok else "SOME FAILED")
sys.exit(0 if ok else 1)

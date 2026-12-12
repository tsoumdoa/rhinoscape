#! python2
# Hands the current step to the smoke client and blocks Rhino until the client has compared
# its incremental scene with a fresh snapshot. The plugin keeps serving the pipe meanwhile.
# Files must be closed explicitly: IronPython keeps them open (and locked) until GC otherwise.
import System, os, time
LABELS = ["initial", "move", "delete", "hide layer", "undo", "camera", "end"]

def read(path):
    with open(path) as f:
        return f.read()

def write(path, text):
    with open(path, "w") as f:
        f.write(text)

d = System.Environment.GetEnvironmentVariable("RS_SMOKE_DIR")
counter = os.path.join(d, "rhino-counter")
n = int(read(counter)) if os.path.exists(counter) else 0
write(os.path.join(d, "rhino-step-%d" % n), LABELS[n])
answer = os.path.join(d, "client-step-%d" % n)
end = time.time() + 60
result = "TIMEOUT"
while time.time() < end:
    if os.path.exists(answer):
        try:
            result = read(answer)
            break
        except IOError:
            pass
    time.sleep(0.05)
with open(System.Environment.GetEnvironmentVariable("RS_SMOKE_LOG"), "a") as log:
    log.write("step %d %s: %s\n" % (n, LABELS[n], result))
write(counter, str(n + 1))

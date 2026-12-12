import sys, cv2, numpy as np
s = sys.argv[1]; pre = sys.argv[2]
d = np.loadtxt(s + '\\' + pre + '_disp.txt')
L = cv2.imread(s + '\\' + pre + '_L.png', 0).astype(np.float32)
for name, x0, y0, x1, y1 in [('face',450,300,750,650),('torso',380,650,780,1100),('legs',380,1100,780,1700),
                             ('window',0,0,300,400),('window_r',800,0,1080,400),('laptop',0,550,300,900),('floor',0,1700,1080,2160)]:
    m = (d[:,0]>=x0)&(d[:,0]<x1)&(d[:,1]>=y0)&(d[:,1]<y1)
    med = np.median(d[m,2]) if m.sum() else float('nan')
    sh = cv2.Laplacian(L[y0:y1,x0:x1], cv2.CV_32F).var()
    print(f'{name:9s} n={m.sum():3d} disparity median={med:6.1f}px sharpness={sh:7.1f}')

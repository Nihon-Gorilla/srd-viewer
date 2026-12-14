"""Depth Anything V2 Small（Apache-2.0）を fp16 の ONNX に書き出す（配布版の depthcast が DirectML で使う）。
入力 image [1,3,h,w] float16（ImageNet の平均・分散で正規化、h・w は 14 の倍数）、出力 depth [1,h,w]（相対の逆深度）。
h・w は可変（DirectML では使う時に大きさを固定してセッションを作る）。CUDA の PyTorch が要る。
  python export_onnx.py [出力先]   # 既定 depth/Models/da2s_fp16.onnx
"""
import os
import sys

import torch
from transformers import AutoModelForDepthEstimation

out = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "..", "..", "depth", "Models", "da2s_fp16.onnx")
os.makedirs(os.path.dirname(os.path.abspath(out)), exist_ok=True)
m = AutoModelForDepthEstimation.from_pretrained("depth-anything/Depth-Anything-V2-Small-hf").eval().cuda().half()


class W(torch.nn.Module):
    def __init__(self, m):
        super().__init__()
        self.m = m

    def forward(self, x):
        return self.m(pixel_values=x).predicted_depth


x = torch.randn(1, 3, 644, 364, device="cuda", dtype=torch.float16)
torch.onnx.export(W(m), x, out, input_names=["image"], output_names=["depth"], opset_version=17, dynamo=False,
                  dynamic_axes={"image": {2: "h", 3: "w"}, "depth": {1: "h", 2: "w"}})
print("wrote", os.path.abspath(out))

"""MediaPipe の hand_landmarker.task の 2 つの TFLite（手のひら検出・21 点）を ONNX に直す（TensorFlow も MediaPipe の実行部分も使わない）。
手の操作を MediaPipe の本体なし（ONNX Runtime だけ）で動かすため。MediaPipe Tasks は使っている間、利用状況の統計を Google に送るので、配布版ではそれを入れない。
重みは元の float16 のまま入れて、読み込み時に float32 にする（Cast。ONNX Runtime が読み込み時にたたむ）。
TFLite の形式は MediaPipe に入っている schema_py_generated（flatbuffers）で読む。使う演算子だけ対応:
DEQUANTIZE CONV_2D DEPTHWISE_CONV_2D PRELU ADD MAX_POOL_2D PAD RESIZE_BILINEAR RESHAPE CONCATENATION MEAN FULLY_CONNECTED LOGISTIC
4 次元のテンソルは中では NCHW で持ち、入口で NHWC→NCHW、RESHAPE の前で NCHW→NHWC に戻す。
使い方（変換の時だけ mediapipe パッケージの TFLite の形式の定義を使う）:
  python hand_tfl2onnx.py <hand_landmarker.task> <出力フォルダ>   → hand_palm.onnx, hand_lm.onnx"""
import sys
import numpy as np
import onnx
from onnx import helper, numpy_helper, TensorProto
from mediapipe.tasks.metadata import schema_py_generated as S

OPN = {v: k for k, v in S.BuiltinOperator.__dict__.items() if not k.startswith("_")}
NP = {S.TensorType.FLOAT32: np.float32, S.TensorType.FLOAT16: np.float16, S.TensorType.INT32: np.int32, S.TensorType.INT64: np.int64}


def convert(src, dst):
    buf = open(src, "rb").read()
    m = S.Model.GetRootAsModel(buf, 0)
    g = m.Subgraphs(0)
    T = [g.Tensors(i) for i in range(g.TensorsLength())]
    name = lambda i: "t%d" % i
    shape = lambda i: [int(v) for v in T[i].ShapeAsNumpy()] if T[i].ShapeLength() else []

    def const(i):
        t = T[i]
        b = m.Buffers(t.Buffer())
        if b.DataLength() == 0:
            return None
        return np.frombuffer(b.DataAsNumpy().tobytes(), NP[t.Type()]).reshape(shape(i))

    consts = {}   # tensor index -> numpy (float32 化済み)
    nodes, inits = [], []
    layout = {}   # tensor index -> "nchw" / "plain"
    uid = [0]

    def tmp(p="x"):
        uid[0] += 1
        return f"{p}_{uid[0]}"

    def init(arr, p="c"):
        n = tmp(p)
        arr = np.ascontiguousarray(arr)
        if arr.dtype == np.float32 and arr.size >= 64 and np.array_equal(arr.astype(np.float16).astype(np.float32), arr):
            h = n + "_h"   # 元が float16 の重み: そのまま float16 で持って Cast
            inits.append(numpy_helper.from_array(arr.astype(np.float16), h))
            nodes.append(helper.make_node("Cast", [h], [n], to=TensorProto.FLOAT))
        else:
            inits.append(numpy_helper.from_array(arr, n))
        return n

    def act(out_name, fa):
        """fused activation（NONE 0, RELU 1, RELU6 3）"""
        if fa == 0:
            return out_name, None
        mid = tmp("pre")
        if fa == 1:
            return mid, helper.make_node("Relu", [mid], [out_name])
        if fa == 3:
            return mid, helper.make_node("Clip", [mid, init(np.float32(0)), init(np.float32(6))], [out_name])
        raise NotImplementedError("activation %d" % fa)

    def emit(op_out, fa, make):
        o, post = act(op_out, fa)
        nodes.append(make(o))
        if post is not None:
            nodes.append(post)

    # 入口
    gin = [g.Inputs(i) for i in range(g.InputsLength())]
    gout = [g.Outputs(i) for i in range(g.OutputsLength())]
    inputs = []
    for i in gin:
        s = shape(i)
        inputs.append(helper.make_tensor_value_info("input", TensorProto.FLOAT, ["N"] + s[1:]))
        nodes.append(helper.make_node("Transpose", ["input"], [name(i)], perm=[0, 3, 1, 2]))
        layout[i] = "nchw"

    def val(i):
        """入力テンソルの名前（定数なら initializer にする）"""
        if i in consts:
            return init(consts[i])
        c = const(i)
        if c is not None:
            return init(c.astype(np.float32) if c.dtype == np.float16 else c)
        return name(i)

    def cval(i):
        if i in consts:
            return consts[i]
        c = const(i)
        return None if c is None else (c.astype(np.float32) if c.dtype == np.float16 else c)

    for k in range(g.OperatorsLength()):
        op = g.Operators(k)
        oc = m.OperatorCodes(op.OpcodeIndex())
        code = OPN[max(oc.BuiltinCode(), oc.DeprecatedBuiltinCode())]
        ins = [op.Inputs(j) for j in range(op.InputsLength())]
        outs = [op.Outputs(j) for j in range(op.OutputsLength())]
        o = outs[0]
        opt = op.BuiltinOptions()

        def O(cls):
            x = cls(); x.Init(opt.Bytes, opt.Pos); return x

        if code == "DEQUANTIZE":
            consts[o] = const(ins[0]).astype(np.float32)
            continue
        if code in ("CONV_2D", "DEPTHWISE_CONV_2D"):
            x = O(S.Conv2DOptions if code == "CONV_2D" else S.DepthwiseConv2DOptions)
            w = cval(ins[1]); b = cval(ins[2]) if len(ins) > 2 and ins[2] >= 0 else None
            if code == "CONV_2D":
                W = w.transpose(0, 3, 1, 2); group = 1          # OHWI -> OIHW
            else:
                C = shape(ins[0])[3]
                W = w.transpose(3, 0, 1, 2); group = C           # 1HW(C*M) -> (C*M)1HW
            pad = "SAME_UPPER" if x.Padding() == S.Padding.SAME else "VALID"
            args = [name(ins[0]), init(W)] + ([init(b)] if b is not None else [])
            dil = [x.DilationHFactor() or 1, x.DilationWFactor() or 1]
            emit(name(o), x.FusedActivationFunction(), lambda out: helper.make_node(
                "Conv", args, [out], auto_pad=pad, strides=[x.StrideH(), x.StrideW()], group=group, dilations=dil))
            layout[o] = "nchw"
        elif code == "PRELU":
            a = cval(ins[1])
            a = a.reshape(-1, 1, 1) if a.ndim == 3 else a        # HWC(1,1,C) -> C11
            if a.ndim == 3 and a.shape[0] == 1:
                pass
            nodes.append(helper.make_node("PRelu", [name(ins[0]), init(a.reshape(-1, 1, 1).astype(np.float32))], [name(o)]))
            layout[o] = layout.get(ins[0])
        elif code == "ADD":
            x = O(S.AddOptions)
            a, b = val(ins[0]), val(ins[1])
            emit(name(o), x.FusedActivationFunction(), lambda out: helper.make_node("Add", [a, b], [out]))
            layout[o] = layout.get(ins[0]) or layout.get(ins[1])
        elif code == "MAX_POOL_2D":
            x = O(S.Pool2DOptions)
            pad = "SAME_UPPER" if x.Padding() == S.Padding.SAME else "VALID"
            emit(name(o), x.FusedActivationFunction(), lambda out: helper.make_node(
                "MaxPool", [name(ins[0])], [out], auto_pad=pad, kernel_shape=[x.FilterHeight(), x.FilterWidth()],
                strides=[x.StrideH(), x.StrideW()]))
            layout[o] = "nchw"
        elif code == "PAD":
            p = cval(ins[1]).astype(np.int64)                    # NHWC [[b,a],...]
            if layout.get(ins[0]) == "nchw":
                p = p[[0, 3, 1, 2]]
            pads = np.concatenate([p[:, 0], p[:, 1]]).astype(np.int64)
            nodes.append(helper.make_node("Pad", [name(ins[0]), init(pads)], [name(o)], mode="constant"))
            layout[o] = layout.get(ins[0])
        elif code == "RESIZE_BILINEAR":
            x = O(S.ResizeBilinearOptions)
            hw = cval(ins[1]).astype(np.int64)
            N, H, W_, C = shape(o)
            _, h0, w0, _ = shape(ins[0])
            mode = "align_corners" if x.AlignCorners() else ("half_pixel" if x.HalfPixelCenters() else "asymmetric")
            sc = np.array([1, 1, H / h0, W_ / w0], np.float32)   # 大きさでなく倍率で（バッチの数が変わってもよいように）
            nodes.append(helper.make_node("Resize", [name(ins[0]), "", init(sc)], [name(o)],
                                          mode="linear", coordinate_transformation_mode=mode))
            layout[o] = "nchw"
        elif code == "RESHAPE":
            src_ = name(ins[0])
            if layout.get(ins[0]) == "nchw":
                t = tmp("nhwc")
                nodes.append(helper.make_node("Transpose", [src_], [t], perm=[0, 2, 3, 1])); src_ = t
            tgt = np.array(shape(o), np.int64)
            if tgt[0] == 1:
                tgt[0] = -1   # バッチ（何枚かまとめて推論できるように）
            nodes.append(helper.make_node("Reshape", [src_, init(tgt)], [name(o)]))
            layout[o] = "plain"
        elif code == "CONCATENATION":
            x = O(S.ConcatenationOptions)
            ax = x.Axis()
            nchw = all(layout.get(i) == "nchw" for i in ins)
            nd = len(shape(o))
            if ax < 0:
                ax += nd
            if nchw and nd == 4:
                ax = [0, 2, 3, 1][ax]
            emit(name(o), x.FusedActivationFunction(), lambda out: helper.make_node("Concat", [val(i) for i in ins], [out], axis=ax))
            layout[o] = "nchw" if nchw and nd == 4 else "plain"
        elif code == "MEAN":
            x = O(S.ReducerOptions)
            axes = cval(ins[1]).astype(np.int64).reshape(-1)
            if layout.get(ins[0]) == "nchw":
                axes = np.array([[0, 2, 3, 1][a] for a in axes], np.int64)
            keep = int(x.KeepDims())
            nodes.append(helper.make_node("ReduceMean", [name(ins[0])], [name(o)], axes=[int(v) for v in axes], keepdims=keep))
            layout[o] = "nchw" if keep else "plain"
            if keep:   # 1x1 の空間なので NHWC と NCHW の違いは後の RESHAPE / FC で消える
                pass
        elif code == "FULLY_CONNECTED":
            x = O(S.FullyConnectedOptions)
            w = cval(ins[1]); b = cval(ins[2]) if len(ins) > 2 and ins[2] >= 0 else None
            src_ = name(ins[0])
            if len(shape(ins[0])) != 2:
                t = tmp("flat")
                if layout.get(ins[0]) == "nchw":
                    t0 = tmp("nhwc"); nodes.append(helper.make_node("Transpose", [src_], [t0], perm=[0, 2, 3, 1])); src_ = t0
                nodes.append(helper.make_node("Reshape", [src_, init(np.array([-1, w.shape[1]], np.int64))], [t])); src_ = t
            args = [src_, init(w.astype(np.float32))] + ([init(b.astype(np.float32))] if b is not None else [])
            emit(name(o), x.FusedActivationFunction(), lambda out: helper.make_node("Gemm", args, [out], transB=1))
            layout[o] = "plain"
        elif code == "LOGISTIC":
            nodes.append(helper.make_node("Sigmoid", [name(ins[0])], [name(o)]))
            layout[o] = layout.get(ins[0])
        else:
            raise NotImplementedError(code)

    outputs = []
    for j, i in enumerate(gout):
        nm = f"out{j}"
        src_ = name(i)
        if layout.get(i) == "nchw":
            t = tmp("nhwc"); nodes.append(helper.make_node("Transpose", [src_], [t], perm=[0, 2, 3, 1])); src_ = t
        nodes.append(helper.make_node("Identity", [src_], [nm]))
        outputs.append(helper.make_tensor_value_info(nm, TensorProto.FLOAT, ["N"] + shape(i)[1:]))
    graph = helper.make_graph(nodes, "g", inputs, outputs, inits)
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 17)], producer_name="tfl2onnx")
    model.ir_version = 8
    onnx.checker.check_model(model)
    onnx.save(model, dst)
    print(dst, len(nodes), "nodes")


if __name__ == "__main__":
    import os, tempfile, zipfile
    task, out = sys.argv[1], sys.argv[2]
    with tempfile.TemporaryDirectory() as td:
        zipfile.ZipFile(task).extractall(td)
        convert(os.path.join(td, "hand_detector.tflite"), os.path.join(out, "hand_palm.onnx"))
        convert(os.path.join(td, "hand_landmarks_detector.tflite"), os.path.join(out, "hand_lm.onnx"))

# Bundled YuNet portrait locator

This directory contains the small **face location** model used to find a portrait in CV pages and embedded images. The bundled model locates faces and leaves text extraction to the local CV parser.

- File: `face_detection_yunet_2026may.onnx`
- Source: OpenCV Zoo, https://github.com/opencv/opencv_zoo/tree/main/models/face_detection_yunet
- Download: https://media.githubusercontent.com/media/opencv/opencv_zoo/main/models/face_detection_yunet/face_detection_yunet_2026may.onnx
- Retrieved: 2026-11-08
- Size: **229,738 bytes**
- SHA-256: **ebafce4e3c118d6554634be5c27ab333b4c047a9a8c3faf1d7cf93101c22f0f0**
- License: MIT; original notice is preserved in `LICENSE.YuNet.txt`.

The official 2026-May export uses the same 2023-March YuNet weights with symbolic input height/width. The original 2023-March export has fixed input dimensions under ONNX Runtime; the dynamic official export allows a CV page to be resized to a bounded longest edge and padded to a multiple of 32 without editing the model locally. See the upstream README notes 8-9.

Inference follows OpenCV's reference `modules/objdetect/src/face_detect.cpp`: raw 0-255 planar **BGR** input, no mean subtraction/channel swap; output tensors `cls`, `obj`, `bbox`, `kps` for strides 8/16/32; score sqrt(clamped class * object score); box center/size decode followed by IoU suppression. Source: https://github.com/opencv/opencv/blob/4.x/modules/objdetect/src/face_detect.cpp

The implementation adds conservative image/face bounds, landmark sanity checks and confidence threshold 0.88. A single confident face can produce a square head/shoulders crop, at most 640 px. No face or multiple faces do not automatically replace an avatar. The whole detector runs locally through the CPU `Microsoft.ML.OnnxRuntime` package, pinned to 1.31.1; this runtime is separate from the 229 KB model asset.

Model/license/provenance files are copied to `Models/YuNet` in build and publish outputs. Missing assets or native runtime errors return unavailable (`FaceCount = -1`), so manual avatar upload and the existing avatar can remain available. Image decoding and CPU inference are bounded; cancellation is checked before/after synchronous inference, not guaranteed to interrupt an already-running native inference mid-call.

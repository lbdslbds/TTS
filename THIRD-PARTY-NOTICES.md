# Third-party components

The Windows portable application uses [Windows App SDK and WinUI](https://github.com/microsoft/WindowsAppSDK), [Windows ML](https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning), [ONNX Runtime](https://github.com/microsoft/onnxruntime), [DirectML](https://github.com/microsoft/DirectML), [Microsoft.ML.Tokenizers](https://github.com/dotnet/machinelearning), [System.Numerics.Tensors](https://github.com/dotnet/runtime) and the [Microsoft Visual C++ runtime](https://learn.microsoft.com/cpp/windows/redistributing-visual-cpp-files). Each is subject to its respective license. Exact package versions are recorded in the project lock files.

The [Qwen3-TTS 0.6B CustomVoice](https://huggingface.co/Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice) weights by the Qwen team and [community ONNX conversion](https://huggingface.co/elbruno/Qwen3-TTS-12Hz-0.6B-CustomVoice-ONNX) by Bruno Capuano are available separately under [Apache License 2.0](https://www.apache.org/licenses/LICENSE-2.0). Neither weights nor tokenizer data are included in this archive.

The inference implementation follows the [Qwen3-TTS model interface](https://github.com/QwenLM/Qwen3-TTS) and the [ElBruno.QwenTTS ONNX export format](https://github.com/elbruno/ElBruno.QwenTTS).

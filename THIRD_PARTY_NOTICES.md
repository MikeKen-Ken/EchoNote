# 第三方组件与许可声明（Third-Party Notices）

本软件使用或引用以下第三方开源组件及数据，其各自版权与许可条款保持不变：

## 第三方组件（按需下载或引用）

- **sherpa-onnx** (k2-fsa), Apache License 2.0
- **SenseVoice small model** (FunAudioLLM), via sherpa-onnx model releases
- **Whisper base / small models** (OpenAI), MIT License, via sherpa-onnx model releases
- **Silero VAD**, MIT License
- **3D-Speaker CAM++ speaker model** (zh-cn, 16k common), Apache License 2.0, via sherpa-onnx model releases
- **NAudio**, MIT License
- **H.NotifyIcon**, MIT License
- **JsonRepairSharp** (C# port of josdejong/jsonrepair), MIT License, Copyright (c) 2023 Thijs Elenbaas
- **VB-Audio Virtual Cable**: 由用户自行从 vb-audio.com 安装，不随本软件再分发

## 随源码打包的数据文件

- **pinyin-data** (mozillazg), MIT License, Copyright (c) 2016 mozillazg: `src/Flora.Core/Resources/pinyin.txt`（去声调拼音表，用于词库近音匹配）
- **OpenCC** (BYVoid), Apache License 2.0: `src/Flora.Core/Resources/t2s.txt`（繁简对照字符表，用于统一 Whisper 中文转写结果）

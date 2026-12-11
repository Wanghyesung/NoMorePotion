using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

/*///////////////////////////////////////////
            PerfFixItem · PerfFixBackup
기능 : 자동 개선 한 줄 (에셋 하나 · 고칠 것 하나) · 적용 전 반입 설정 사본 (되돌리기용)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfFixItem
{
    public string Path = "";
    public string Name = "";
    public string Kind = "";
    public string What = "";
    public string Risk = "";
    public float SaveMB;
    public int TargetSize;
    public bool Selected;
}

[Serializable]
public sealed class PerfFixBackup
{
    public string Created = "";
    public List<string> Paths = new List<string>();
    public List<string> Before = new List<string>();
    public List<string> Applied = new List<string>();
}

/*///////////////////////////////////////////
            StudioPerfAutoFix
기능 : 진단 결과로 '반입 설정' 만 자동으로 고친다 — 텍스처 Max Size · 압축 · Read/Write · UI 밉맵, 긴 소리 Load Type
       원본 그림 · 소리 파일은 건드리지 않는다. 적용 전 반입 설정 전체(EditorJsonUtility)를 Logs/PerfDoctor/autofix-<stamp>.json 에 남겨
       '마지막 적용 되돌리기' 로 그대로 돌린다 (.meta 는 Unity 가 다시 쓴다 — 텍스트로 손대지 않는다)
       코드 문제(GC · 생성 · 끊김)는 자동으로 고치지 않는다 — 진단이 짚은 줄을 사람이(또는 에이전트가) 고친다
       기본 선택: 위험이 적은 것만 (4096 이상 → 2048, 압축, UI 밉맵, 긴 소리). 2048 → 1024 · Read/Write 끄기는 고르면 한다
 *///////////////////////////////////////////

public static class StudioPerfAutoFix
{
    public const string KIND_SIZE = "size";
    public const string KIND_COMPRESS = "compress";
    public const string KIND_READABLE = "readable";
    public const string KIND_MIPMAP = "mipmap";
    public const string KIND_AUDIO = "audio";
    private const string BACKUP_PREFIX = "autofix-";
    private const string REVERTED_SUFFIX = ".reverted";
    private const string PLATFORM = "Standalone";
    private const float MB = 1024.0f * 1024.0f;
    private const float KB = 1024.0f;
    private const int SAFE_MAX_SIZE = 2048;
    private const float BGM_SECONDS = 30.0f;

    private static readonly Regex m_refReadsPixels = new Regex(@"\b(GetPixels?\d*|GetPixelData|GetRawTextureData|ReadPixels|EncodeTo\w+|\.vertices|GetVertices|\.triangles)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static int m_iReadsPixels = -1;

    // ───────────── 찾기 ─────────────

    // 보고서의 모든 조사(시작 · 씬 · 끝)에 나온 에셋 — 지금 반입 설정을 다시 읽어 아직 고칠 것만
    public static List<PerfFixItem> Collect(PerfDoctorReport _refReport)
    {
        List<PerfFixItem> listOut = new List<PerfFixItem>();
        if (_refReport == null)
            return listOut;

        Dictionary<string, PerfAssetRow> hashRow = new Dictionary<string, PerfAssetRow>();
        AddRows(hashRow, _refReport.CensusStart);
        if (_refReport.CensusScenes != null)
        {
            for (int i = 0; i < _refReport.CensusScenes.Count; ++i)
                AddRows(hashRow, _refReport.CensusScenes[i]);
        }

        AddRows(hashRow, _refReport.CensusEnd);
        foreach (KeyValuePair<string, PerfAssetRow> tPair in hashRow)
        {
            PerfAssetRow refRow = tPair.Value;
            string strPath = StudioPerfRules.AssetPathOf(refRow);
            if (string.IsNullOrEmpty(strPath) == true)
                continue;

            AssetImporter refImp = AssetImporter.GetAtPath(strPath);
            if (refImp is TextureImporter refTex)
                CollectTexture(listOut, strPath, refRow, refTex);
            else if (refImp is AudioImporter refAudio)
                CollectAudio(listOut, strPath, refRow, refAudio);
        }

        listOut.Sort((_refA, _refB) => _refB.SaveMB.CompareTo(_refA.SaveMB));
        return listOut;
    }

    private static void AddRows(Dictionary<string, PerfAssetRow> _hashRow, PerfCensus _refCensus)
    {
        if (_refCensus == null || _refCensus.Assets == null)
            return;

        for (int i = 0; i < _refCensus.Assets.Count; ++i)
        {
            PerfAssetRow refRow = _refCensus.Assets[i];
            _hashRow[refRow.Type + "/" + refRow.Name] = refRow;
        }
    }

    private static void CollectTexture(List<PerfFixItem> _listOut, string _strPath, PerfAssetRow _refRow, TextureImporter _refTex)
    {
        float fMB = _refRow.Bytes * Mathf.Max(1, _refRow.Copies) / MB;
        int iSize = Mathf.Max(_refRow.Width, _refRow.Height);
        int iMax = EffectiveMaxSize(_refTex);
        bool bUi = _refTex.textureType == TextureImporterType.Sprite || _refTex.textureType == TextureImporterType.GUI;

        if (iSize > SAFE_MAX_SIZE && iMax > SAFE_MAX_SIZE)
        {
            float fRatio = (float)SAFE_MAX_SIZE / iSize;
            _listOut.Add(new PerfFixItem
            {
                Path = _strPath, Name = _refRow.Name, Kind = KIND_SIZE, TargetSize = SAFE_MAX_SIZE, Selected = true,
                What = $"Max Size {iSize} → {SAFE_MAX_SIZE}",
                Risk = "가까이 크게 보면 조금 흐려질 수 있다",
                SaveMB = fMB * (1.0f - fRatio * fRatio),
            });
        }
        else if (iSize == SAFE_MAX_SIZE && iMax >= SAFE_MAX_SIZE && _refRow.Bytes >= 4.0f * MB)
        {
            _listOut.Add(new PerfFixItem
            {
                Path = _strPath, Name = _refRow.Name, Kind = KIND_SIZE, TargetSize = SAFE_MAX_SIZE / 2, Selected = false,
                What = $"Max Size {iSize} → {SAFE_MAX_SIZE / 2}",
                Risk = "화면에 크게 보이는 텍스처면 눈에 띄게 흐려진다 — 보고 고른다",
                SaveMB = fMB * 0.75f,
            });
        }

        if (IsUncompressedFormat(_refRow.Format) == true && _refRow.Bytes >= MB && IsCompressedSetting(_refTex) == false)
        {
            _listOut.Add(new PerfFixItem
            {
                Path = _strPath, Name = _refRow.Name, Kind = KIND_COMPRESS, Selected = bUi == false,
                What = $"{_refRow.Format} → 압축 (BC7 · DXT)",
                Risk = bUi == true ? "UI · 픽셀 그림은 번질 수 있다 — 보고 고른다" : "거의 차이 없다",
                SaveMB = fMB * 0.75f,
            });
        }

        if (_refTex.isReadable == true && _refRow.Bytes >= 256.0f * KB)
        {
            _listOut.Add(new PerfFixItem
            {
                Path = _strPath, Name = _refRow.Name, Kind = KIND_READABLE, Selected = false,
                What = "Read/Write 끄기",
                Risk = ProjectReadsPixels() == true ? "코드에서 픽셀 · 정점을 읽는 곳이 있다 — 이 텍스처를 읽는지 확인하고 고른다" : "코드에서 픽셀을 읽는 곳을 못 찾았다",
                SaveMB = fMB * 0.5f,
            });
        }

        if (bUi == true && _refTex.mipmapEnabled == true && _refRow.Bytes >= 128.0f * KB)
        {
            _listOut.Add(new PerfFixItem
            {
                Path = _strPath, Name = _refRow.Name, Kind = KIND_MIPMAP, Selected = true,
                What = "UI 그림 밉맵 끄기",
                Risk = "UI 를 아주 작게 줄여 그리면 거칠어질 수 있다",
                SaveMB = fMB * 0.25f,
            });
        }
    }

    private static void CollectAudio(List<PerfFixItem> _listOut, string _strPath, PerfAssetRow _refRow, AudioImporter _refAudio)
    {
        if (_refRow.LoadType != nameof(AudioClipLoadType.DecompressOnLoad) || _refRow.Length < 10.0f)
            return;

        if (_refAudio.defaultSampleSettings.loadType != AudioClipLoadType.DecompressOnLoad)
            return;

        bool bBgm = _refRow.Length >= BGM_SECONDS;
        _listOut.Add(new PerfFixItem
        {
            Path = _strPath, Name = _refRow.Name, Kind = KIND_AUDIO, Selected = true,
            What = $"{_refRow.Length:F0}초 Decompress On Load → {(bBgm == true ? "Streaming" : "Compressed In Memory")}",
            Risk = bBgm == true ? "배경음이면 차이 없다" : "재생할 때 CPU 를 조금 더 쓴다",
            SaveMB = _refRow.Bytes * Mathf.Max(1, _refRow.Copies) / MB * 0.8f,
        });
    }

    // ───────────── 적용 · 되돌리기 ─────────────

    // 반환: 백업 파일 경로 (아무것도 안 했으면 빈 문자열)
    public static string Apply(List<PerfFixItem> _listItem)
    {
        PerfFixBackup refBackup = new PerfFixBackup { Created = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
        Dictionary<string, List<PerfFixItem>> hashByPath = new Dictionary<string, List<PerfFixItem>>();
        for (int i = 0; i < _listItem.Count; ++i)
        {
            if (_listItem[i].Selected == false)
                continue;

            if (hashByPath.TryGetValue(_listItem[i].Path, out List<PerfFixItem> listPath) == false)
            {
                listPath = new List<PerfFixItem>();
                hashByPath.Add(_listItem[i].Path, listPath);
            }

            listPath.Add(_listItem[i]);
        }

        if (hashByPath.Count == 0)
            return "";

        // 먼저 모두 백업 — 도중에 실패해도 되돌릴 수 있게
        foreach (KeyValuePair<string, List<PerfFixItem>> tPair in hashByPath)
        {
            AssetImporter refImp = AssetImporter.GetAtPath(tPair.Key);
            if (refImp == null)
                continue;

            refBackup.Paths.Add(tPair.Key);
            refBackup.Before.Add(EditorJsonUtility.ToJson(refImp));
            List<string> listWhat = new List<string>();
            for (int i = 0; i < tPair.Value.Count; ++i)
                listWhat.Add(tPair.Value[i].What);

            refBackup.Applied.Add(string.Join(" · ", listWhat));
        }

        string strBackup = Path.Combine(PerfDoctorEnv.ReportDir, $"{BACKUP_PREFIX}{PerfDoctorEnv.Stamp()}.json");
        PerfDoctorEnv.Write(strBackup, JsonUtility.ToJson(refBackup, true));

        int iDone = 0;
        try
        {
            AssetDatabase.StartAssetEditing();
            foreach (KeyValuePair<string, List<PerfFixItem>> tPair in hashByPath)
            {
                EditorUtility.DisplayProgressBar("성능 진단 — 자동 개선", tPair.Key, (float)iDone / hashByPath.Count);
                AssetImporter refImp = AssetImporter.GetAtPath(tPair.Key);
                bool bChanged = false;
                for (int i = 0; i < tPair.Value.Count; ++i)
                    bChanged |= ApplyOne(refImp, tPair.Value[i]);

                if (bChanged == true)
                {
                    EditorUtility.SetDirty(refImp);
                    refImp.SaveAndReimport();
                }

                ++iDone;
            }
        }
        finally
        {
            AssetDatabase.StopAssetEditing();
            EditorUtility.ClearProgressBar();
        }

        Debug.Log($"[성능 진단] 자동 개선 {iDone}개 에셋 반입 설정을 바꿨다 — 되돌리기: 진단 창 '마지막 적용 되돌리기' ({PerfDoctorEnv.Relative(strBackup)})");
        return strBackup;
    }

    private static bool ApplyOne(AssetImporter _refImp, PerfFixItem _refItem)
    {
        if (_refImp is TextureImporter refTex)
        {
            TextureImporterPlatformSettings refPlatform = refTex.GetPlatformTextureSettings(PLATFORM);
            switch (_refItem.Kind)
            {
                case KIND_SIZE:
                    refTex.maxTextureSize = Mathf.Min(refTex.maxTextureSize, _refItem.TargetSize);
                    if (refPlatform.overridden == true)
                    {
                        refPlatform.maxTextureSize = Mathf.Min(refPlatform.maxTextureSize, _refItem.TargetSize);
                        refTex.SetPlatformTextureSettings(refPlatform);
                    }

                    return true;
                case KIND_COMPRESS:
                    refTex.textureCompression = TextureImporterCompression.Compressed;
                    if (refPlatform.overridden == true)
                    {
                        refPlatform.format = TextureImporterFormat.Automatic;
                        refPlatform.textureCompression = TextureImporterCompression.Compressed;
                        refTex.SetPlatformTextureSettings(refPlatform);
                    }

                    return true;
                case KIND_READABLE:
                    refTex.isReadable = false;
                    return true;
                case KIND_MIPMAP:
                    refTex.mipmapEnabled = false;
                    return true;
            }
        }
        else if (_refImp is AudioImporter refAudio && _refItem.Kind == KIND_AUDIO)
        {
            AudioClipLoadType eType = _refItem.What.Contains("Streaming") == true ? AudioClipLoadType.Streaming : AudioClipLoadType.CompressedInMemory;
            AudioImporterSampleSettings tDefault = refAudio.defaultSampleSettings;
            tDefault.loadType = eType;
            refAudio.defaultSampleSettings = tDefault;
            if (refAudio.ContainsSampleSettingsOverride(PLATFORM) == true)
            {
                AudioImporterSampleSettings tPlatform = refAudio.GetOverrideSampleSettings(PLATFORM);
                tPlatform.loadType = eType;
                refAudio.SetOverrideSampleSettings(PLATFORM, tPlatform);
            }

            return true;
        }

        return false;
    }

    public static string LatestBackup()
    {
        if (Directory.Exists(PerfDoctorEnv.ReportDir) == false)
            return "";

        string[] arrFile = Directory.GetFiles(PerfDoctorEnv.ReportDir, BACKUP_PREFIX + "*.json");
        Array.Sort(arrFile, StringComparer.Ordinal);
        for (int i = arrFile.Length - 1; i >= 0; --i)
        {
            if (arrFile[i].EndsWith(REVERTED_SUFFIX + ".json", StringComparison.Ordinal) == false)
                return arrFile[i];
        }

        return "";
    }

    // 백업한 반입 설정을 그대로 덮고 다시 임포트 — 끝나면 파일 이름에 .reverted 를 붙여 두 번 돌리지 않는다
    public static int Revert(string _strBackup)
    {
        if (File.Exists(_strBackup) == false)
            return 0;

        PerfFixBackup refBackup = JsonUtility.FromJson<PerfFixBackup>(File.ReadAllText(_strBackup));
        int iDone = 0;
        try
        {
            AssetDatabase.StartAssetEditing();
            for (int i = 0; i < refBackup.Paths.Count; ++i)
            {
                AssetImporter refImp = AssetImporter.GetAtPath(refBackup.Paths[i]);
                if (refImp == null)
                    continue;

                EditorJsonUtility.FromJsonOverwrite(refBackup.Before[i], refImp);
                EditorUtility.SetDirty(refImp);
                refImp.SaveAndReimport();
                ++iDone;
            }
        }
        finally
        {
            AssetDatabase.StopAssetEditing();
        }

        File.Move(_strBackup, Path.ChangeExtension(_strBackup, null) + REVERTED_SUFFIX + ".json");
        Debug.Log($"[성능 진단] 자동 개선 되돌림 — {iDone}개 에셋 반입 설정을 적용 전으로");
        return iDone;
    }

    // ───────────── 도우미 ─────────────

    private static int EffectiveMaxSize(TextureImporter _refTex)
    {
        TextureImporterPlatformSettings refPlatform = _refTex.GetPlatformTextureSettings(PLATFORM);
        return refPlatform.overridden == true ? refPlatform.maxTextureSize : _refTex.maxTextureSize;
    }

    private static bool IsCompressedSetting(TextureImporter _refTex)
    {
        TextureImporterPlatformSettings refPlatform = _refTex.GetPlatformTextureSettings(PLATFORM);
        if (refPlatform.overridden == true)
            return refPlatform.format == TextureImporterFormat.Automatic ? refPlatform.textureCompression != TextureImporterCompression.Uncompressed : IsUncompressedFormat(refPlatform.format.ToString()) == false;

        return _refTex.textureCompression != TextureImporterCompression.Uncompressed;
    }

    private static bool IsUncompressedFormat(string _strFormat)
    {
        switch (_strFormat)
        {
            case "RGBA32":
            case "ARGB32":
            case "BGRA32":
            case "RGB24":
            case "RGBAHalf":
            case "RGBAFloat":
            case "RGB48":
            case "RGBA64":
            case "R8G8B8A8_SRGB":
            case "R8G8B8A8_UNorm":
            case "B8G8R8A8_SRGB":
            case "B8G8R8A8_UNorm":
                return true;
            default:
                return false;
        }
    }

    // 우리 코드(외부 에셋 폴더 밖)에 픽셀 · 정점을 읽는 줄이 있나 — 한 번만 본다
    private static bool ProjectReadsPixels()
    {
        if (m_iReadsPixels >= 0)
            return m_iReadsPixels == 1;

        m_iReadsPixels = 0;
        string[] arrGuid = AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets" });
        for (int i = 0; i < arrGuid.Length && m_iReadsPixels == 0; ++i)
        {
            string strPath = AssetDatabase.GUIDToAssetPath(arrGuid[i]);
            if (strPath.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) == false || strPath.StartsWith("Assets/imports/", StringComparison.OrdinalIgnoreCase) == true || strPath.Contains("/Plugins/") == true || strPath.Contains(PerfDoctorEnv.TOOL_FOLDER) == true)
                continue;

            string strFull = Path.GetFullPath(Path.Combine(Application.dataPath, "..", strPath));
            if (File.Exists(strFull) == true && m_refReadsPixels.IsMatch(File.ReadAllText(strFull)) == true)
                m_iReadsPixels = 1;
        }

        return m_iReadsPixels == 1;
    }
}

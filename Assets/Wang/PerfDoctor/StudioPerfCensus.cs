using System;
using System.Collections.Generic;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Profiling;
using Object = UnityEngine.Object;

/*///////////////////////////////////////////
            PerfAssetRow
기능 : 메모리에 올라온 에셋 한 종류 (텍스처 · 메시 · 소리 · 클립 · 재질 · 셰이더 · 폰트)
       이름 · 크기 · 형식이 같은 것은 한 줄로 묶고 Copies 에 개수를 센다 (중복 로드 찾기)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfAssetRow
{
    public string Type;
    public string Name;
    public long Bytes;
    public int Copies;
    public int Width;
    public int Height;
    public string Format;
    public int Mips;
    public bool Readable;
    public int Vertices;
    public float Length;
    public string LoadType;
    public int Channels;
}

/*///////////////////////////////////////////
            PerfTypeTotal
기능 : 에셋 종류 하나의 합계 (개수 · 바이트)
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfTypeTotal
{
    public string Type;
    public int Count;
    public long Bytes;
}

/*///////////////////////////////////////////
            PerfNameCount
기능 : 이름(또는 컴포넌트 종류) 하나의 개수
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfNameCount
{
    public string Name;
    public int Count;
}

/*///////////////////////////////////////////
            PerfCensus
기능 : 한 순간의 메모리 조사 — 관리 힙 · 전체 메모리 · 종류별 에셋 상위 · 이름별 오브젝트 수 · 비용 큰 컴포넌트 수
       시작 · 끝 두 장을 비교해 "늘어나는 것"(누수 · 풀 없음)을 찾는다
 *///////////////////////////////////////////

[Serializable]
public sealed class PerfCensus
{
    public string Label;
    public float Seconds;
    public long MonoUsedBytes;
    public long MonoHeapBytes;
    public long TotalAllocatedBytes;
    public long TotalReservedBytes;
    public long GfxDriverBytes;
    public int GameObjects;
    public int MaterialInstances;
    public List<PerfTypeTotal> Totals = new List<PerfTypeTotal>();
    public List<PerfAssetRow> Assets = new List<PerfAssetRow>();
    public List<PerfNameCount> Objects = new List<PerfNameCount>();
    public List<PerfNameCount> Components = new List<PerfNameCount>();
}

/*///////////////////////////////////////////
            StudioPerfCensus
기능 : 메모리 조사 한 장을 만든다 — 플레이어(StudioPerfCapture)와 에디터 바로 진단(StudioPerfLive)이 같이 쓴다
       조사하는 프레임은 프로파일러 마커 StudioPerf.Census 로 감싸 분석에서 뺀다 (조사 자체가 할당 · 끊김을 만든다)
       씬을 불러온 뒤의 조사(TakeScene)는 StudioPerf.SceneCensus 로 감싼다 — 측정 도구 몫으로 빠지되 '끝 조사'로 세지 않는다
       씬 조사가 있으면 '판 도중' 비교는 마지막 씬 조사부터 한다 (타이틀 → 게임 씬 로딩을 누수로 잘못 보지 않게)
 *///////////////////////////////////////////

public static class StudioPerfCensus
{
    public const string MARKER_NAME = "StudioPerf.Census";
    public const string SCENE_MARKER_NAME = "StudioPerf.SceneCensus";
    public const string SCENE_LABEL_PREFIX = "scene:";
    private const int TOP_ASSETS_PER_TYPE = 40;
    private const int TOP_OBJECT_NAMES = 60;
    private const string CLONE_SUFFIX = "(Clone)";
    private const string INSTANCE_SUFFIX = " (Instance)";

    private static readonly ProfilerMarker m_tMarker = new ProfilerMarker(MARKER_NAME);
    private static readonly ProfilerMarker m_tSceneMarker = new ProfilerMarker(SCENE_MARKER_NAME);

    private static readonly Type[] m_arrAssetType =
    {
        typeof(Texture2D), typeof(RenderTexture), typeof(Cubemap), typeof(Texture2DArray),
        typeof(Mesh), typeof(AudioClip), typeof(AnimationClip), typeof(Material), typeof(Shader), typeof(Font),
    };

    private static readonly Type[] m_arrComponentType =
    {
        typeof(Renderer), typeof(Animator), typeof(ParticleSystem), typeof(Canvas), typeof(Collider), typeof(Collider2D),
        typeof(Rigidbody), typeof(Rigidbody2D), typeof(AudioSource), typeof(Light), typeof(Camera),
    };

    // _funcKeep 이 null 이면 모두 센다 (플레이어). 에디터는 에디터 자신의 리소스를 거른다
    public static PerfCensus Take(string _strLabel, float _fSeconds, Predicate<Object> _funcKeep)
    {
        return TakeWith(m_tMarker, _strLabel, _fSeconds, _funcKeep);
    }

    // 씬을 불러오고 자리 잡은 뒤 — Label 은 "scene:<씬 이름>"
    public static PerfCensus TakeScene(string _strScene, float _fSeconds, Predicate<Object> _funcKeep)
    {
        return TakeWith(m_tSceneMarker, SCENE_LABEL_PREFIX + _strScene, _fSeconds, _funcKeep);
    }

    private static PerfCensus TakeWith(ProfilerMarker _tMarker, string _strLabel, float _fSeconds, Predicate<Object> _funcKeep)
    {
        using (_tMarker.Auto())
        {
            PerfCensus refCensus = new PerfCensus
            {
                Label = _strLabel,
                Seconds = _fSeconds,
                MonoUsedBytes = Profiler.GetMonoUsedSizeLong(),
                MonoHeapBytes = Profiler.GetMonoHeapSizeLong(),
                TotalAllocatedBytes = Profiler.GetTotalAllocatedMemoryLong(),
                TotalReservedBytes = Profiler.GetTotalReservedMemoryLong(),
                GfxDriverBytes = Profiler.GetAllocatedMemoryForGraphicsDriver(),
            };

            CountObjects(refCensus);
            CountComponents(refCensus);
            for (int i = 0; i < m_arrAssetType.Length; ++i)
                CollectAssets(refCensus, m_arrAssetType[i], _funcKeep);

            return refCensus;
        }
    }

    // 이름별 GameObject 수 — "(Clone)" 을 떼야 같은 프리팹끼리 묶인다
    private static void CountObjects(PerfCensus _refCensus)
    {
        Transform[] arrTr = Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        _refCensus.GameObjects = arrTr.Length;
        Dictionary<string, int> hashCount = new Dictionary<string, int>();
        for (int i = 0; i < arrTr.Length; ++i)
        {
            string strName = arrTr[i].name;
            if (strName.EndsWith(CLONE_SUFFIX, StringComparison.Ordinal) == true)
                strName = strName.Substring(0, strName.Length - CLONE_SUFFIX.Length).TrimEnd();

            hashCount.TryGetValue(strName, out int iCount);
            hashCount[strName] = iCount + 1;
        }

        foreach (KeyValuePair<string, int> tPair in hashCount)
            _refCensus.Objects.Add(new PerfNameCount { Name = tPair.Key, Count = tPair.Value });

        _refCensus.Objects.Sort(CompareCountDesc);
        if (_refCensus.Objects.Count > TOP_OBJECT_NAMES)
            _refCensus.Objects.RemoveRange(TOP_OBJECT_NAMES, _refCensus.Objects.Count - TOP_OBJECT_NAMES);
    }

    private static void CountComponents(PerfCensus _refCensus)
    {
        for (int i = 0; i < m_arrComponentType.Length; ++i)
        {
            Object[] arrObj = Object.FindObjectsByType(m_arrComponentType[i], FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            _refCensus.Components.Add(new PerfNameCount { Name = m_arrComponentType[i].Name, Count = arrObj.Length });
        }
    }

    private static void CollectAssets(PerfCensus _refCensus, Type _refType, Predicate<Object> _funcKeep)
    {
        Object[] arrObj = Resources.FindObjectsOfTypeAll(_refType);
        PerfTypeTotal refTotal = new PerfTypeTotal { Type = _refType.Name };
        Dictionary<string, PerfAssetRow> hashRow = new Dictionary<string, PerfAssetRow>();
        for (int i = 0; i < arrObj.Length; ++i)
        {
            Object refObj = arrObj[i];
            if (refObj == null)
                continue;

            // 하위 클래스는 자기 종류에서 센다 (CustomRenderTexture 는 RenderTexture 에서 한 번만)
            if (refObj.GetType() != _refType && IsCountedElsewhere(refObj.GetType()) == true)
                continue;

            if (_funcKeep != null && _funcKeep(refObj) == false)
                continue;

            long lBytes = Profiler.GetRuntimeMemorySizeLong(refObj);
            ++refTotal.Count;
            refTotal.Bytes += lBytes;

            if (_refType == typeof(Material) && refObj.name.EndsWith(INSTANCE_SUFFIX, StringComparison.Ordinal) == true)
                ++_refCensus.MaterialInstances;

            PerfAssetRow refRow = MakeRow(refObj, _refType, lBytes);
            string strKey = $"{refRow.Name}|{refRow.Bytes}|{refRow.Width}x{refRow.Height}|{refRow.Format}";
            if (hashRow.TryGetValue(strKey, out PerfAssetRow refSame) == true)
            {
                ++refSame.Copies;
                continue;
            }

            hashRow.Add(strKey, refRow);
        }

        _refCensus.Totals.Add(refTotal);
        List<PerfAssetRow> listRow = new List<PerfAssetRow>(hashRow.Values);
        listRow.Sort(CompareBytesDesc);
        int iTake = Mathf.Min(TOP_ASSETS_PER_TYPE, listRow.Count);
        for (int i = 0; i < iTake; ++i)
            _refCensus.Assets.Add(listRow[i]);
    }

    private static bool IsCountedElsewhere(Type _refType)
    {
        for (int i = 0; i < m_arrAssetType.Length; ++i)
        {
            if (m_arrAssetType[i] == _refType)
                return true;
        }

        return false;
    }

    private static PerfAssetRow MakeRow(Object _refObj, Type _refType, long _lBytes)
    {
        PerfAssetRow refRow = new PerfAssetRow { Type = _refType.Name, Name = _refObj.name, Bytes = _lBytes, Copies = 1, Format = "", LoadType = "" };
        if (_refObj is Texture2D refTex2D)
        {
            refRow.Width = refTex2D.width;
            refRow.Height = refTex2D.height;
            refRow.Format = refTex2D.format.ToString();
            refRow.Mips = refTex2D.mipmapCount;
            refRow.Readable = refTex2D.isReadable;
        }
        else if (_refObj is RenderTexture refRt)
        {
            refRow.Width = refRt.width;
            refRow.Height = refRt.height;
            refRow.Format = refRt.antiAliasing > 1 ? $"{refRt.graphicsFormat} MSAA{refRt.antiAliasing}" : refRt.graphicsFormat.ToString();
            refRow.Mips = refRt.useMipMap == true ? 2 : 1;
        }
        else if (_refObj is Texture refTex)
        {
            refRow.Width = refTex.width;
            refRow.Height = refTex.height;
            refRow.Format = refTex.graphicsFormat.ToString();
            refRow.Mips = refTex.mipmapCount;
            refRow.Readable = refTex.isReadable;
        }
        else if (_refObj is Mesh refMesh)
        {
            refRow.Vertices = refMesh.vertexCount;
            refRow.Readable = refMesh.isReadable;
        }
        else if (_refObj is AudioClip refClip)
        {
            refRow.Length = refClip.length;
            refRow.LoadType = refClip.loadType.ToString();
            refRow.Channels = refClip.channels;
        }
        else if (_refObj is AnimationClip refAnim)
        {
            refRow.Length = refAnim.length;
        }

        return refRow;
    }

    private static int CompareCountDesc(PerfNameCount _refA, PerfNameCount _refB)
    {
        return _refB.Count.CompareTo(_refA.Count);
    }

    private static int CompareBytesDesc(PerfAssetRow _refA, PerfAssetRow _refB)
    {
        return (_refB.Bytes * _refB.Copies).CompareTo(_refA.Bytes * _refA.Copies);
    }
}

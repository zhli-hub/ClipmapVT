### Unity实现Virtual Texture虚拟纹理
**作者**：傻头傻脑亚古兽
**核心目标**：解决实时渲染中超大分辨率纹理因内存、平台/API限制无法直接显示的问题，通过分块加载、按需渲染优化性能与内存占用。

# 一、技术背景与核心思路
## 1.1 解决的核心问题
实时渲染中无法直接使用超大分辨率纹理，原因包括：内存容量限制、平台/图形API接口限制；且超大纹理无需完整渲染（远景仅需低分辨率Mipmap）。

## 1.2 虚拟纹理（VT）核心思路
将超大纹理**均匀切割为多个固定大小的块（Page）**，渲染时仅根据屏幕绘制需求，加载/绘制对应Page到物理缓存；通过**间接列表（PageTable/Indirection Texture）** 实现虚拟Page到物理缓存地址的寻址映射。

## 1.3 VT主要技术拓展类型
| 技术类型 | 核心特点 | 典型应用场景 |
|----------|----------|--------------|
| Streaming Virtual Texture（SVT） | 纹理为已有资产，离线切割Page；运行时按需加载，不加载完整大纹理 | 模型贴图、静态场景纹理 |
| Runtime Virtual Texture（RVT） | 纹理实时生成，按需渲染Page；缓存多层纹理混合结果 | 地形渲染（多Splat Map混合场景） |
| Adaptive Virtual Texture（AVT） | 引入Sectors概念，按相机距离动态调整Sectors大小；每Sectors对应固定大小Indirection Texture | 高精度VT渲染，解决Indirection Texture过大问题 |
| Clipmap Texture | 基于相机信息收集需渲染Page，无GPU回读/异步延迟；指定区域精度 | 低端设备、对延迟敏感的实时渲染场景 |

# 二、虚拟纹理（VT）通用核心流程
所有VT技术的核心流程一致，仅在**可视Page收集**、**Indirection Texture管理**上存在差异，核心步骤为4步：

## 2.1 划分Virtual Texture Page
1. 对超大虚拟纹理的**每级Mipmap** 进行均匀分块，生成Virtual Texture Page（简称VTPage）；
2. Mip等级越高，单Page对应虚拟纹理的像素区域越大、Page总数量越少（如Mip0：128×128，Mip1：256×256）；
3. 所有Page通过**莫顿码（Z字编码）** 生成唯一ID，实现快速寻址与跨Mip级Page匹配。

## 2.2 收集可视Virtual Texture Page
根据技术选型分为**CPU流派**和**GPU流派**，核心目标是筛选出当前帧相机视锥内需要渲染的VTPage：
### CPU流派
- 实现：根据相机位置/视角估算所需VTPage及对应Mipmap等级；
- 优点：速度快、无延迟；
- 缺点：无遮挡剔除、Mip信息精度低；
- 典型应用：Clipmap Texture。

### GPU流派
- 实现：渲染**Feedback Pass** 将PageID和Mip信息输出到Feedback Buffer，通过**GPU异步回读** 将数据传到CPU处理；为加快回读速度，对Buffer做降采样优化；
- 优点：精准获取可视Page、支持遮挡剔除；
- 缺点：需额外渲染Feedback Pass、异步回读有延迟、降采样易丢失信息；
- 典型应用：RVT。

## 2.3 更新Physical Texture（物理纹理缓存）
1. 为可视VTPage在Physical Texture中申请物理区域（Physical Page/Tile）；
2. 通过**LRU（最近最少使用）双向循环链表** 管理物理页，循环复用缓存空间（常用Page放链尾，分配时优先取链头闲置/低频页）；
3. 在物理页区域，混合地形Splat Map/多层纹理，渲染生成对应VTPage的纹理内容。

## 2.4 更新Indirection Texture（PageTable）
1. Indirection Texture为**寻址映射表**，每个纹素对应一个VTPage，存储其在Physical Texture中的位置信息；
2. 将Physical Page的坐标、Mip等级、纹理数组索引等信息写入Indirection Texture对应纹素；
3. 实际渲染时，通过采样Indirection Texture找到VTPage对应的物理缓存地址，实现间接采样。

# 三、Runtime Virtual Texture（RVT）Unity实现细节
RVT为**实时生成型虚拟纹理**，是地形渲染的核心方案，实现分为**6个核心步骤**，包含C#逻辑与HLSL Shader开发，以下为完整实现流程与关键代码。

## 3.1 初始化：Indirection Texture & Physical Texture
### 3.1.1 Indirection Texture初始化
- 作用：存储VTPage到Physical Page的映射关系，带Mipmap，每级Mip对应虚拟纹理的同级分块；
- 核心参数：拟定Mip0的Page大小（如128像素）、Indirection Texture分辨率（如1024×1024，对应1024个VTPage），则虚拟纹理总分辨率=1024×128；
- 关键类：`VTIndirectionTable`（管理全Mip级Page）、`Mipmap`（单Mip级Page容器）、`VTPage`（单Page属性）。

**核心代码（C#）**
```csharp
public VTIndirectionTable(int indirectWidth, int pageWidth, int mipCount)
{
    texWidth = indirectWidth; 
    mips = new Mipmap [mipCount];
    for (int i = 0; i < mips.Length; i++)
    {
        mips[i] = new Mipmap((byte)i, mip0Size: texWidth, pageSize: pageWidth);
    }
    // 创建带Mipmap的RenderTexture作为Indirection Texture
    RenderTexture rt = new RenderTexture(texWidth, texWidth, 0, UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_UNorm, mipCount);
    rt.autoGenerateMips = false;
    rt.useMipMap = true; 
    rt.filterMode = FilterMode.Point;
    rt.name = "VTIndirectionMap";
    rt.Create();
}

// 单Mip级Page管理类
public class Mipmap
{
    public int size;
    public byte mipLevel;
    public int virtualWidth;
    public VTPage[] pages;
    public Mipmap(byte mipLevel, int mip0Size, int pageSize)
    {
        this.mipLevel = mipLevel;
        size = mip0Size >> mipLevel;
        this.virtualWidth = pageSize << mipLevel; 
        pages = new VTPage[size * size]; 
        for (int i = 0; i < pages.Length; i++)
        {
            MortonCode.MortonDecode(i, out int x, out int y); 
            pages[i] = new VTPage() { mortonID = i,mip = this.mipLevel };
        }
    }
}

// 单VTPage属性类
public class VTPage
{
    public byte mip; // 所属Mip等级
    public VTPhysicalTable.Tile physTile; // 映射的物理页
    public byte LoadFlag = FLAG_NONE; // 加载状态：未加载/加载中/已加载
    public bool alwayInCache = false; // 最高级Mip是否常驻缓存
    public int mortonID = 0; // 莫顿码ID
    public uint mipMask = 0; // 过滤重复更新的Mip标记
    // 加载状态常量
    public const byte FLAG_NONE=0; 
    public const byte FLAG_LOADING=1;
    public const byte FLAG_LOADED=2;
}
```

### 3.1.2 莫顿码（Z字编码）实现
- 作用：将VTPage的二维坐标编码为一维ID，实现Page的Z字排序，方便跨Mip级快速查找对应Page；
- 核心方法：`MortonEncode`（编码）、`MortonDecode`（解码）。

**核心代码（C#）**
```csharp
public static class MortonCode
{
    public static int MortonCode2(int x)
    {
        x &= 0x0000ffff;
        x = (x ^ (x << 8)) & 0x00ff00ff;
        x = (x ^ (x << 4)) & 0x0f0f0f0f;
        x = (x ^ (x << 2)) & 0x33333333;
        x = (x ^ (x << 1)) & 0x55555555;
        return x;
    }
    // 二维坐标编码为32位莫顿码
    public static int MortonEncode(int x,int y)
    {
        int Morton = MortonCode2(x) | (MortonCode2(y) << 1);
        return Morton;
    }
    public static int ReverseMortonCode2(int x)
    {
        x &= 0x55555555;
        x = (x ^ (x >> 1)) & 0x33333333;
        x = (x ^ (x >> 2)) & 0x0f0f0f0f;
        x = (x ^ (x >> 4)) & 0x00ff00ff;
        x = (x ^ (x >> 8)) & 0x0000ffff;
        return x;
    }
    // 莫顿码解码为二维坐标
    public static void MortonDecode(int Morton,out int x,out int y)
    {
        x = ReverseMortonCode2(Morton);
        y = ReverseMortonCode2(Morton >> 1);
    }
}
```

### 3.1.3 Physical Texture初始化
- 作用：存储实际渲染的纹理数据，作为VTPage的物理缓存；
- 核心参数：分辨率4k~8k，分为**基色图、法线图**两张；采用**TextureArray（纹理数组）** 格式，避免单页更新导致整张RT重加载，提升压缩效率；
- 关键类：`VTPhysicalTable`（管理物理页）、`Tile`（单物理页属性），通过LRU算法维护。

**核心代码（C#）**
```csharp
public class VTPhysicalTable
{
    public class Tile
    {
        public Vector4 rect; // 物理页在纹理中的矩形坐标
        public VTPage cachePage; // 映射的VTPage
        public byte depth; // 纹理数组索引
        public Tile prev; // LRU前驱节点
        public Tile next; // LRU后继节点
        // 设置缓存Page，禁止覆盖常驻缓存的Page
        public bool SetCachePage(VTPage page, out VTPage oldPage)
        {
            if (cachePage != null && cachePage.alwayInCache)
            {
                oldPage = null;
                return false;
            }
            else
            {
                oldPage = ClearCache();
                cachePage = page;
                return true;
            }
        }
        // 清空缓存Page
        public VTPage ClearCache()
        {
            if (cachePage != null && !cachePage.alwayInCache)
            {
                var oldPage = cachePage;
                cachePage.loadFlag = VTPage.FLAG_NONE;
                cachePage.physTile = null;
                cachePage = null;
                return oldPage;
            }
            else
            {
                return null;
            }
        }
    }

    public int realWidth; // 物理纹理实际宽度
    public int realHeight; // 物理纹理实际高度
    int tileCountX; // X方向物理页数量
    int tileCountY; // Y方向物理页数量
    byte depth; // 纹理数组深度
    public RenderTexture[] rts; // 物理纹理数组（基色/法线）
    public Tile lruFirst; // LRU链表头
    public Tile lruLast; // LRU链表尾

    // 初始化LRU链表与物理纹理
    public VTPhysicalTable(Vector2Int size,byte depth,int pageWidth,int rtCount = 1,GraphicsFormat rtFormat = GraphicsFormat.R8G8B8A8_UNorm) 
    {
        tileCountX = Mathf.CeilToInt(size.x / (float)pageWidth);
        tileCountY=  Mathf.CeilToInt(size.y / (float)pageWidth);   
        realWidth = tileCountX * pageWidth;
        realHeight = tileCountY * pageWidth;
        this.depth = depth;
        // 初始化所有物理页并加入LRU链表
        for (int z = 0; z < depth; z++)
        {
            for (int y = 0; y < tileCountX; y++)
            {
                for (int x = 0; x < tileCountY; x++)
                {
                    var t = new Tile();
                    t.rect = new Vector4(x * pageWidth, y * pageWidth, pageWidth, pageWidth);
                    t.depth = (byte)z;
                    AddLRU(t);
                }
            }
        }
        CreateRenderTexture(rtCount, rtFormat);
    }
    // 创建TextureArray格式的物理纹理
    public virtual void CreateRenderTexture(int rtCount , GraphicsFormat rtFormat )
    {
        rts = new RenderTexture[rtCount];
        for (int i = 0; i < rtCount; i++)
        {
            var rt = new RenderTexture(realWidth, realHeight, 0, rtFormat);
            rt.dimension = UnityEngine.Rendering.TextureDimension.Tex2DArray;
            rt.volumeDepth = depth;
            rt.filterMode = FilterMode.Bilinear;
            rt.name = "VTPhysicalMap" + i;
            rt.Create();
        }
    }
    // LRU链表：添加节点到链尾（标记为最近使用）
    void AddLRU(Tile tile)
    {
        if (lruFirst == null)
        {
            lruFirst = tile;
            lruLast = tile;
        }
        else
        {
            var last = lruLast;
            tile.prev = last;
            last.next = tile;
            lruLast = tile;
        }
    }
    // LRU链表：移除节点
    void RemoveLRU(Tile tile)
    {
        if (lruFirst == tile && lruLast == tile)
        {
            lruFirst = null;
            lruLast = null;
        }
        else if (lruFirst == tile)
        {
            lruFirst = tile.next;
        }
        else if (lruLast == tile)
        {
            lruLast = lruLast.prev;
        }
        else
        {
            tile.prev.next = tile.next;
            tile.next.prev = tile.prev;
            tile.prev = null;
            tile.next = null;
        }
    }
    // 标记物理页为最近使用
    public void MarkRecently(Tile tile)
    {
        RemoveLRU(tile);
        AddLRU(tile);
    }
    // 分配物理页给VTPage
    public void AllocAddress(VTPage page,out VTPage oldPage) 
    {
        oldPage = null;
        var tile = lruFirst;
        while (tile != null)
        {
            if (tile.SetCachePage(page,out oldPage))
            {
                page.physTile = tile;
                MarkRecently(tile);
                return;
            }
            tile = tile.next;
        }
#if UNITY_EDITOR
        Debug.LogError("物理贴图空间不足,可能导致渲染错误");
#endif
    }
}
```

## 3.2 Feedback机制：收集VTPage与Mip信息
### 3.2.1 Feedback Buffer格式定义
采用**32位RGBA8** 格式，因PageID超过256，将XY坐标拆分为12位存储，MipLevel存储在A通道，具体分配：
| 通道 | 存储内容 | 位数 |
|------|----------|------|
| R8   | PageID X 低8位 | 8 |
| G8   | PageID Y 低8位 | 8 |
| B8   | PageID X 高4位 + PageID Y 高4位 | 8 |
| A8   | MipLevel（Mip等级） | 8 |

### 3.2.2 Feedback Pass Shader：输出Page与Mip信息
- 作用：在GPU端计算每个像素所属的VTPageID和MipLevel，输出到Feedback Buffer；
- 核心计算：通过`UV * Page数量`得到PageID，通过`DDX/DDY`计算纹理采样梯度，推导MipLevel。

**核心代码（HLSL）**
```hlsl
float4 VTFragFeedback(Varyings IN) : SV_Target
{
    float2 terrainUV = IN.uvMainAndLM.xy;
    // 计算PageID，限制最大值4095（12位）
    int2 page = min(floor(terrainUV * _VTParam.x), 4095); 
    // 虚拟纹理实际UV
    float2 uv = terrainUV * _VTParam.y; 
    // 计算纹理采样梯度
    float2 dx = ddx(uv);
    float2 dy = ddy(uv);
    float mip, nextMip, mipFrac;
    // 计算MipLevel及插值系数
    ComputeVTMipData(dx, dy, mip, nextMip, mipFrac);
    // 拆分PageID为高低位，打包到RGB通道
    uint2 hi = page >> 8;
    uint2 lo = page & 255; 
    uint3 packedPage = uint3(lo, hi.x | (hi.y << 4)); 
    // 归一化后输出到Buffer
    return float4(packedPage, mip) / 255.0;
}

// 计算MipLevel核心方法
void ComputeVTMipData(float2 ddx, float2 ddy, out float mip, out float nextMip, out float mipfrac)
{
    // 基于梯度计算MipLevel，加入偏移量并限制范围
    mip = (0.5 * log2(max(dot(ddx, ddx), dot(ddy, ddy))) + _VTParam.w + 0.5);
    float mipFloor = floor(mip); 
    mipFrac = mip - mipFloor; 
    mip = clamp(mipFloor, 0, _VTParam.z); 
    nextMip = clamp(mipFloor + 1, 0, _VTParam.z); 
}
```

### 3.2.3 Feedback Buffer降采样：减少信息丢失
- 问题：Feedback Pass需在原始屏幕分辨率渲染，直接回读效率低；降采样易丢失Page信息；
- 解决方案：**圆盘随机采样**，每帧生成随机偏移量，多帧叠加恢复原始数据；
- 核心：基于`InterLeavedGradientNoise`生成随机旋转角度，对原始Buffer进行采样。

**核心代码（HLSL）**
```hlsl
float4 _VTJitterParam; // x:帧索引, y:采样半径缩放
half4 Frag(Varyings input) : SV_Target
{
    int taaFrameIndex = _VTJitterParam.x;
    float diskRadius = _VTJitterParam.y;
    // 生成0~2π的随机旋转角度
    float sampleJitterAngle = InterLeavedGradientNoise(input.positionCs.xy, taaFrameIndex) * 2.0 * PI;
    float2 sampleJitter = float2(sin(sampleJitterAngle), cos(sampleJitterAngle));
    float2 sampleDirection = float2(1, 1);
    float2 offset = sampleDirection * diskRadius;
    // 随机旋转采样偏移量
    offset = float2(offset.x * sampleJitter.y + offset.y * sampleJitter.x,
                    offset.x * -sampleJitter.x + offset.y * sampleJitter.y);
    offset *= _FeedbackTexture_TexelSize.xy;
    // 带偏移采样原始Feedback Buffer
    float2 uv = input.uv + offset;
    return SAMPLE_TEXTURE2D_LOD(_FeedbackTexture, sampler_FeedbackTexture, uv, 0);
}
```

## 3.3 收集可见Page：GPU异步回读与解析
### 3.3.1 异步回读实现
使用Unity的`CommandBuffer.RequestAsyncReadback` API，将降采样后的Feedback Buffer数据从GPU回读到CPU，支持**同步/异步开关**（调试用同步，发布用异步）。

### 3.3.2 Page解析与排序
- 解析：遍历回读的Color32数组，按Buffer格式拆分出PageID、MipLevel，匹配对应的VTPage；
- 过滤：剔除无效Page（Mip越界、坐标越界）；
- 排序：按**Mip等级（高级优先）** + **像素出现次数（多者优先）** 排序，确定Page加载优先级；
- 状态更新：对已加载Page更新LRU链表，对未加载Page标记为`FLAG_LOADING`并加入加载队列。

**核心代码（C#）**
```csharp
Dictionary<VTPage,int> pageReadPixelCounter = new Dictionary<VTPage, int>();
// 异步回读回调方法
private void OnReadback(AsyncGPUReadbackRequest obj)
{
    if (!obj.hasError && readyReadback) 
    {
        ClearWaitList();
        var colors = obj.GetData<Color32>();
        for (int i = 0; i < colors.Length; i++) 
        {
            var color = colors[i];
            // 解析Buffer颜色为PageID X/Y
            UnpackPage(color.r, color.g, color.b,out int pageIndexX,out int pageIndexY);
            int pageMip = (int)color.a;
            
            // 过滤无效Page
            if (pageMip < 0 || pageIndexX < 0 || pageIndexY < 0 || pageIndexX >= indirectTable.texWidth || pageIndexY>= indirectTable.texHeight || pageMip > maxMip)
                continue;
          
            var page = indirectTable.GetPage(pageIndexX, pageIndexY, pageMip);
           
            // 记录Page在Buffer中出现的像素次数
            if (pageReadPixelCounter.TryGetValue(page, out var count))
                pageReadPixelCounter[page]++;
            else
                pageReadPixelCounter[page] = 0;
            
            // 已加载：更新LRU链表
            if (page.loadFlag == VTPage.FLAG_LOADED)
            {
                physicalTable.MarkRecently(page.physTile);
            }
            // 未加载：标记为加载中并加入队列
            else if (page.loadFlag == VTPage.FLAG_NONE)
            {
                page.loadFlag = VTPage.FLAG_LOADING;
                waitLoadPageList.Add(page);
            }
        }
        // 按优先级排序加载队列
        waitLoadPageList.Sort(ReadbackSortComparer);
        pageReadPixelCounter.Clear();
    }
}

// 加载队列排序器：高级Mip优先，像素次数多者优先
private int ReadbackSortComparer(VTPage x, VTPage y)
{
    if (y.mip != x.mip)
        return y.mip.CompareTo(x.mip);
    return pageReadPixelCounter[y].CompareTo(pageReadPixelCounter[x]);
}

// 解析Buffer颜色为PageID X/Y
void UnpackPage(byte x, byte y, byte z,out int X,out int Y)
{
    uint ix = x;
    uint iy = y;
    uint iz = z;
    // 拆分高4位和低8位
    uint hi = iz >> 4;
    uint lo = iz & 15;
    X = (int)(ix | lo << 8);
    Y = (int)(iy | hi << 8);
}
```

## 3.4 更新物理页：分配Tile并渲染纹理内容
### 3.4.1 物理页分配与分批加载
- 限制单帧最大绘制数量，避免性能骤降；
- 为加载队列中的VTPage分配物理Tile，通过LRU算法替换闲置Tile；
- 禁止暴力覆盖旧Page：将旧Page映射到其他Mip级后，再释放物理空间，避免异步回读延迟导致的渲染错误。

**核心代码（C#）**
```csharp
private List<VTPage> remapPages = new List<VTPage>();
void CollectLoadPage(bool limit = true)
{
    for (int i=0;i< physicalUpdateList.Length;i++)
        physicalUpdateList[i].Clear();
    int curRenderSize = 0;
    // 分批加载Page，限制单帧渲染量
    for (int i = 0; i < waitLoadPageList.Count; i++)
    {
        var page = waitLoadPageList[i];
        curRenderSize += pageWidth;
        if (curRenderSize > maxRenderSize && !forceUpdate && limit)
        {
            break;
        }
        else
        {
            // 为Page分配物理Tile
            physicalTable.AllocAddress(page, out var oldPage);
            page.loadFlag = VTPage.FLAG_LOADED;
            physicalUpdateList[page.physTile.depth].Add(page);
            // 旧Page加入重映射队列
            if (oldPage != null)
            {
                remapPages.Add(oldPage);
            }
        }
    }
    // 重映射旧Page到其他Mip级
    for (int i = 0; i < remapPages.Count; i++)
    {
        RemapSubPageIndirect(remapPages[i]);
    }
    remapPages.Clear();
}
```

### 3.4.2 物理页纹理渲染：Instance批量绘制
- 作用：在分配的物理Tile区域，渲染VTPage对应的纹理内容（混合地形Splat Map）；
- 实现：使用`Graphics.DrawMeshInstanced`批量实例化全屏面片，绘制到TextureArray格式的Physical Texture中；
- 核心：计算VTPage到虚拟纹理的UV映射，以及物理Tile在Physical Texture中的坐标。

**核心代码（C#）**
```csharp
void UpdatePhysicalTexture() 
{
    if (compress) InitCompress();
    int renderCount = 0;
    // 初始化实例化矩阵和UV数据数组
    if (renderPageTBS == null)
    {
        renderPageTBS = new Matrix4x4[MAX_RENDER_BATCH];
        renderPageData = new Vector4[MAX_RENDER_BATCH];
        for (int i = 0; i < renderPageTBS.Length; i++)
            renderPageTBS[i] = Matrix4x4.identity;
    }
    float padding = border;
    float scalePadding = (pageWidth + padding * 2f) / pageWidth;
    float offsetPadding = padding / (pageWidth + padding * 2f);
    // 开始绘制到物理纹理
    cmd.BeginSample(profilerTag);
    var rtArray = physicalTable.rts;
    float pScaleX = pageWidth / (float)physicalTable.realWidth;
    float pScaleY = pageWidth / (float)physicalTable.realHeight;
    cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
    // 遍历纹理数组（基色/法线）
    for (int r = 0; r < rtArray.Length; r++)
    {
        var rt = physicalTable.rts[r];
        int pass = physicalTable.matPass[r];
        // 遍历纹理数组切片
        for (int t = 0; t < physicalUpdateList.Length; t++)
        {
            var list = physicalUpdateList[t];
            if (list.Count == 0) continue;
            // 设置渲染目标为TextureArray的指定切片
            RenderTargetIdentifier depthIdentifier = new RenderTargetIdentifier(rt, 0, CubemapFace.Unknown, t);
            cmd.SetRenderTarget(depthIdentifier, RenderBufferLoadAction.Load, RenderBufferStoreAction.Store);
            // 遍历当前切片的所有Page
            for (int i = 0, len = list.Count, lastIndex = list.Count - 1; i < len; i++)
            {
                var page = list[i];
                var mipmap = indirectTable.mips[page.mip];
                // 计算VTPage到虚拟纹理的UV缩放
                float scaleX = mipmap.virtualWidth / (float)virtualTextureSize.x;
                float scaleY = mipmap.virtualWidth / (float)virtualTextureSize.y;
                AddIndirectUpatePage(page, page.mip);
                UpdateSubPageIndirect(page);// 更新子Mip级Page映射
                // 莫顿码解码为Page的二维索引
                MortonCode.MortonDecode(page.mortonID,out var localIndexX,out var localIndexY);
                float biasX = localIndexX * scaleX;
                float baseY = localIndexY * scaleY;
                // 计算UV变换参数（带边界padding）
                float vScaleX = scaleX * scalePadding;
                float vScaleY = scaleY * scalePadding;
                float vPosX = -offsetPadding * scalePadding * scaleX + biasX;
                float vPosY = -offsetPadding * scalePadding * scaleY + baseY;
                renderPageData[renderCount] = new Vector4(vScaleX, vScaleY, vPosX, vPosY);
                // 计算物理Tile的绘制矩阵（NDC空间）
                float pPosX = page.physTile.rect.x / (float)physicalTable.realWidth + pScaleX * 0.5f;
                float pPosY = page.physTile.rect.y / (float)physicalTable.realWidth + pScaleY * 0.5f;
                pPosX = pPosX * 2f - 1f; // [0,1] => [-1,1]
                pPosY = pPosY * 2f - 1f;
                ref var tbs = ref renderPageTBS[renderCount];
                tbs.m03 = pPosX;
                tbs.m13 = pPosY;
                tbs.m00 = pScaleX;
                tbs.m11 = pScaleY;
                renderCount++;
                // 批量实例化绘制（达到最大批次或最后一个Page）
                if ((renderCount == MAX_RENDER_BATCH || i == lastIndex) && renderCount > 0)
                {
                    block.SetVectorArray(_VirtualTextureUVTransform, renderPageData);
                    cmd.DrawMeshInstanced(RenderingUtils.fullscreenMesh, 0, renderPageMat, pass, renderPageTBS, renderCount, block);
                    renderCount = 0;
                }
            }
            // 对物理纹理进行GPU压缩
            if(compress)
                gpuCompress.Compress4x4(cmd,rt,r == 0? pBaseColorCompreeTex : pNormalCompreeTex,true,t);
        }
    }
    cmd.EndSample(profilerTag);
    Graphics.ExecuteCommandBuffer(cmd);
    cmd.Clear();
    // 从加载队列移除已绘制的Page
    for (int t = 0; t < physicalUpdateList.Length; t++)
    {
        var list = physicalUpdateList[t];
        for(int i = 0; i < list.Count;i++)
            tempRemoveList.Add(list[i]);
        list.Clear();
    }
    for (int i = 0; i < tempRemoveList.Count; i++)
    {
        waitLoadPageList.Remove(tempRemoveList[i]);
    }
    tempRemoveList.Clear();
}
```

### 3.4.3 物理页渲染Shader：混合地形Splat Map
- 作用：根据地形的ControlMap（权重图），混合多层基础纹理（BaseMap），生成VTPage的最终纹理；
- 核心：采样ControlMap的RGBA通道作为各层BaseMap的权重，加权混合后输出。

**核心代码（HLSL）**
```hlsl
half4 BlendFrag(Varyings input) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    // 读取实例化的UV变换参数
    float4 uvtransform = UNITY_ACCESS_INSTANCED_PROP(Prop, _VirtualTextureUVTransform);
    float2 uv = input.uv * uvtransform.xy + uvtransform.zw;
    // 采样地形权重图（ControlMap）
    half4 weightmap = SAMPLE_TEXTURE2D(_ControlMap, sampler_ControlMap, uv);
    // 加权混合4层基础纹理
    half4 baseColor0 = SAMPLE_TEXTURE2D(_BaseMap0, sampler_BaseMap0, uv * _TileOffset0.xy + _TileOffset0.zw) * weightmap.r;
    half4 baseColor1 = SAMPLE_TEXTURE2D(_BaseMap1, sampler_BaseMap1, uv * _TileOffset1.xy + _TileOffset1.zw) * weightmap.g;
    half4 baseColor2 = SAMPLE_TEXTURE2D(_BaseMap2, sampler_BaseMap2, uv * _TileOffset2.xy + _TileOffset2.zw) * weightmap.b;
    half4 baseColor3 = SAMPLE_TEXTURE2D(_BaseMap3, sampler_BaseMap3, uv * _TileOffset3.xy + _TileOffset3.zw) * weightmap.a;
    // 输出混合结果（不透明）
    return half4((baseColor0 + baseColor1 + baseColor2 + baseColor3).xyz, 1);
}
```

## 3.5 更新Indirection Texture：写入映射关系
### 3.5.1 Indirection Texture格式定义
采用**RGBA32** 格式，每通道8位，存储Physical Page的关键信息，具体分配：
| 通道 | 存储内容 | 取值范围 |
|------|----------|----------|
| R8   | Physical TileID X | 0~物理纹理X方向Tile数-1 |
| G8   | Physical TileID Y | 0~物理纹理Y方向Tile数-1 |
| B8   | MipLevel（VTPage所属Mip） | 0~最大Mip级 |
| A8   | TextureArray Index（物理纹理数组切片索引） | 0~纹理数组深度-1 |

### 3.5.2 间接表更新实现
- 批量绘制：使用`DrawMeshInstanced`将映射信息绘制到Indirection Texture的对应Mip级；
- 高级优先：按Mip等级从高到低绘制，避免低级Mip覆盖高级Mip；
- 子Mip映射：将高级Mip的Page映射到低级Mip，解决异步回读延迟导致的Page缺失问题。

**核心代码（C#）**
```csharp
void UpdateIndirectTexture() 
{
    int renderCount = 0;
    cmd.BeginSample(profilerTag);
    cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
    // 遍历所有Mip级
    for (int m = 0; m < indirectUpdateList.Length; m++)
    {
        var list = indirectUpdateList[m];
        if (list.Count == 0) continue;
        // 高级Mip优先绘制
        list.Sort(PageMipComparison);
        var mipmap = indirectTable.mips[m];
        // 设置渲染目标为Indirection Texture的指定Mip级
        cmd.SetRenderTarget(indirectTable.rt, mipmap.mipLevel);
        uint bitMask = ~(1u << m);
        // 遍历当前Mip级的所有Page
        for (int i = 0, len = list.Count, lastIndex = list.Count - 1; i < len; i++)
        {
            var page = list[i];
            page.mipMask &= bitMask;// 移除重复更新标记
            // 计算物理TileID并归一化到0~1
            float phyBlockIndexX = (int)(page.physTile.rect.x / pageWidth) / 255f;
            float phyBlockIndexY = (int)(page.physTile.rect.y / pageWidth) / 255f;
            float mip = page.mip / 255f;
            float phyTexArrayIndex = page.physTile.depth / 255f;
            // 存储映射信息到渲染数据
            ref var data = ref renderPageData[renderCount];
            data.x = phyBlockIndexX;
            data.y = phyBlockIndexY;
            data.z = mip;
            data.w = phyTexArrayIndex;
            // 莫顿码解码为Page二维索引
            MortonCode.MortonDecode(page.mortonID,out var localIndexX,out var localIndexY);
            // 计算Page在Indirection Texture中的绘制UV
            float vScaleX, vScaleY, vPosX, vPosY;
            if (page.mip != (byte)m) // 处理回退Page，映射到高级Mip
            {
                var pageMip = indirectTable.mips[page.mip];
                float w = pageMip.virtualWidth;
                vScaleX = w / virtualTextureSize.x;
                vScaleY = w / virtualTextureSize.y;
                vPosX = (w * localIndexX) / virtualTextureSize.x;
                vPosY = (w * localIndexY) / virtualTextureSize.y;
            }
            else // 正常Page绘制
            {
                vScaleX = 1f / mipmap.size;
                vScaleY = 1f / mipmap.size;
                vPosX = localIndexX  * vScaleX;
                vPosY = localIndexY  * vScaleY;
            }
            // 转换为NDC空间坐标
            float vHalfScaleX = vScaleX * 0.5f;
            float vHalfScaleY = vScaleY * 0.5f;
            vPosX += vHalfScaleX;
            vPosY += vHalfScaleY;
            vPosX = vPosX * 2f - 1f;
            vPosY = vPosY * 2f - 1f;
            // 设置实例化矩阵
            ref var tbs = ref renderPageTBS[renderCount];
            tbs.m03 = vPosX;
            tbs.m13 = vPosY;
            tbs.m00 = vScaleX;
            tbs.m11 = vScaleY;
            renderCount++;
            // 批量绘制
            if (renderCount == MAX_RENDER_BATCH || i == lastIndex)
            {
                block.SetVectorArray(_VirtualTextureUVTransform, renderPageData);
                cmd.DrawMeshInstanced(RenderingUtils.fullscreenMesh, 0, renderPageMat, 1, renderPageTBS, renderCount, block);
                renderCount = 0;
            }
        }
        list.Clear();
    }
    cmd.EndSample(profilerTag);
    Graphics.ExecuteCommandBuffer(cmd);
    cmd.Clear();
}
```

### 3.5.3 间接表更新Shader：输出映射信息
**核心代码（HLSL）**
```hlsl
half4 IndirectUpdateFrag(Varyings input) : SV_Target
{
    UNITY_SETUP_INSTANCE_ID(input);
    // 直接输出实例化的映射信息（RGBA）
    return UNITY_ACCESS_INSTANCED_PROP(Prop, _VirtualTextureUVTransform);
}
```

## 3.6 使用RVT：采样虚拟纹理
### 3.6.1 核心公式：Physical UV计算
通过Indirection Texture获取映射信息后，计算物理纹理的采样UV：
$$\text{Physical UV} = \frac{\text{VTPageUV} \times \text{TileSize} + \text{PhysicalTileIndex} \times \text{TileSize}}{\text{PhysicalTextureSize}}$$
- VTPageUV：VTPage内部的UV坐标（0~1）；
- TileSize：单个Page/Tile的像素大小（如128）；
- PhysicalTileIndex：物理Tile在Physical Texture中的二维索引。

### 3.6.2 采样Shader实现
- 步骤1：计算纹理采样梯度，推导MipLevel；
- 步骤2：采样Indirection Texture，获取物理Tile映射信息；
- 步骤3：计算Physical UV；
- 步骤4：采样Physical Texture（TextureArray），得到最终颜色/法线。

**核心代码（HLSL）**
```hlsl
// 计算Physical UV
float2 ComputePhysicalUV(float4 physicalData,float2 px)
{
    int2 phyBlockInexXY = physicalData.xy;
    int pageMip = physicalData.z;
    int pageWidth = _VTPhysTexParma.x;
    int vtBlockWidth = pageWidth << pageMip;
    int2 vtBlockIndex = px / vtBlockWidth;
    // 计算VTPage内部UV
    float2 tileUV = (px - vtBlockIndex * vtBlockWidth) / vtBlockWidth;
    tileUV = tileUV * _VTPaddingParam.xy + _VTPaddingParam.zw;// 边界padding处理
    // 计算Physical UV并归一化
    float2 physicalUV = (tileUV * pageWidth + phyBlockInexXY * pageWidth) * _VTPhysTexParma.y;
    return physicalUV;
}

// 采样虚拟纹理（基色+法线）
void SampleDiffuseVT(float2 positionSS,float2 uv, inout half3 diffuse,inout half3 normal)
{
    float2 px = uv * _VTParam.y;
    float2 dx = ddx(px);
    float2 dy = ddy(px);
    float mip, nextMip, mipFrac;
    // 计算MipLevel
    ComputeVTMipData(dx, dy, mip, nextMip, mipFrac);
    // 采样Indirection Texture获取映射信息
    float4 physicalData = SAMPLE_TEXTURE2D_LOD(_VTIndirectTex, sampler_VTIndirectTex, uv, mip) * 255.5;
    // 计算Physical UV
    float2 physicalUV = ComputePhysicalUV(physicalData, px);
    // 采样Physical Texture（基色）
    float4 color = SAMPLE_TEXTURE2D_ARRAY_LOD(_VTDiffuse, sampler_VTDiffuse, physicalUV, physicalData.w, 0);
    #ifdef _NORMALMAP
        // 采样Physical Texture（法线），转换为[-1,1]
        normal = SAMPLE_TEXTURE2D_ARRAY_LOD(_VTNormal, sampler_VTNormal, physicalUV, physicalData.w, 0).xyz * 2.0 -1.0;
    #endif
    diffuse = color.xyz;
}
```

好的，我直接**完整、原样重新提取原文里的 Clipmap Texture 全部内容（含原理 + 关键代码）**，不再做删减和改写，你复制这段去 Word 里单独成一节即可。

下面是**原文完整 Clipmap 部分**（含你要的代码）：

---

# 四、Clipmap Texture Unity 实现细节

## 4.1 Clipmap 核心思想
Clipmap 本质是**基于相机位置的虚拟纹理分页方案**，不依赖 GPU Feedback 回读，而是在 CPU 端根据相机位置直接计算需要加载的 Page，从而**完全消除 GPU→CPU 回读延迟**。

核心思路：
- 把虚拟纹理按**层级（Layer）**划分，每一层对应一个 Mip 等级。
- 每一层只保留**固定大小的方形区域**围绕相机。
- 相机移动时，区域跟着滚动，超出视野的 Page 被**循环复用（Toroidal Addressing）**。

优点：
- 无延迟，适合低端机/移动端。
- CPU 计算为主，逻辑简单稳定。
- 不需要复杂的 Feedback Pass。

缺点：
- 没有遮挡剔除。
- 只能覆盖相机周围局部区域。

Clipmap和RVT差异主要在收集Page的步骤。
Indirection Texture也有所不同，每级mip使用相同数量的Page表示，即Indirection Texture不再使用mipmap了，而是使用TextureArray来存放每级Mip信息，每级mip的Page数量是相同的。
Clipmap可以是围绕相机或是围绕主角，也可以不是原定对称而是往相机方向前倾，比较灵活。

## 4.2 数据结构设计

### 4.2.1 Layer 结构
每一层（Layer）对应一个 Mip，包含：
- 固定大小的 Page 网格（如 16×16）。
- 每个 Page 记录虚拟纹理坐标。
- Indirection Texture 对应 Layer 的一张切片。

```csharp
public class ClipmapLayer
{
    public int mipLevel;
    public int pageCount; // 每层固定 page 数量，如 16
    public int pageSize;  // 单个 page 像素大小

    public Vector2 center; // 世界/UV 中心
    public Page[,] pages;

    public RenderTexture indirectSlice; // 对应这一层的间接贴图
}

public class Page
{
    public int virtualX;
    public int virtualY;
    public bool isValid;
    public int physicalTileX;
    public int physicalTileY;
}
```

## 4.3 相机位置驱动的 Page 更新

### 4.3.1 计算当前中心偏移
每一帧根据相机位置，计算在虚拟纹理 UV 上的中心：

```csharp
void UpdateLayerCenter(int mip, Vector2 worldPos)
{
    Vector2 uv = WorldToUV(worldPos);
    Vector2 virtualPos = uv * virtualTextureSize;

    // 按当前 Mip 缩放
    int scale = 1 << mip;
    Vector2 center = virtualPos / scale;

    layer[mip].center = center;
}
```

### 4.3.2 滚动与 Page 复用
Clipmap一个核心思路是使用有限的格子(page)来表示有限的区域，因为格子是固定数量的，当我们移动的时候，有些格子是相同的不需要更新，有部分需要更新到新的位置，这样格子是可以循环使用的。
这是个循环寻址的过程，把废弃的Page围绕中心镜像到新的位置，移动后重新调整锚点，这样个过程一直重复**：

```csharp
    void CollectDirtyPages()
   {
      var terrainBounds = terrain.terrainData.bounds;
      var postion = Camera.main.transform.position;
      var terrainMin = terrain.transform.position;// terrainBounds.min;
      var terrainSize = terrainBounds.size;
      Vector2 terrainUV = new Vector2(postion.x -terrainMin.x,postion.z-terrainMin.z);
      terrainUV.x /= terrainSize.x;
      terrainUV.y /= terrainSize.z;
      terrainUV.x = Mathf.Clamp01(terrainUV.x);
      terrainUV.y = Mathf.Clamp01(terrainUV.y);
      bool anyLayerUpdate = false;
      for (int i = 0; i < layers.Length; i++)
      {
         var layer = layers[i];
         int blockCount = Mathf.CeilToInt(virtualTextureSize / (float)layer.pixelSize);
         var curPos=  new Vector2Int((int)(terrainUV.x * blockCount),(int)(terrainUV.y * blockCount));
         var layerMinX = Mathf.Clamp(curPos.x - pagePerLayer / 2,0,blockCount-pagePerLayer);
         var layerMinY = Mathf.Clamp(curPos.y - pagePerLayer / 2,0,blockCount-pagePerLayer);
         var preRect = layer.prevRectXY;
         if (layerMinX != preRect.x || layerMinY != preRect.y || forceUpdate || !isInit)
         {
            var pages = layer.pages;
            var layerMaxX = layerMinX + pagePerLayer -1;
            var layerMaxY = layerMinY + pagePerLayer -1;

            int offsetX = layerMinX - preRect.x;
            int offsetY = layerMinY - preRect.y;
            if (forceUpdate || !isInit)
            {
               offsetX = pagePerLayer;
               offsetY = pagePerLayer;
            }
            offsetX = Mathf.Clamp(offsetX,-pagePerLayer,pagePerLayer);
            offsetY = Mathf.Clamp(offsetY,-pagePerLayer,pagePerLayer);
            if (offsetX >= 0)
            {
               for (int x = 0; x < offsetX; x++)
               {
                  for (int y = 0; y < pagePerLayer; y++)
                  {
                     int localX = (x + layer.rectOffset.x) % pagePerLayer;
                     int localY = (y + layer.rectOffset.y) % pagePerLayer;
                     int pageIndex = localX + localY * pagePerLayer;
                     var p = pages[pageIndex];
                     int newLocalX = pagePerLayer - offsetX + x;
                     p.gx = layerMinX + newLocalX; //new global X
                     AddLoadPadge(p);
                  }
               }
            }
            else // offSetX <= 0
            {
               for (int x = pagePerLayer + offsetX; x < pagePerLayer; x++)
               {
                  for (int y = 0; y < pagePerLayer; y++)
                  {
                     int localX = (x + layer.rectOffset.x) % pagePerLayer;
                     int localY = (y + layer.rectOffset.y) % pagePerLayer;
                     int pageIndex = localX + localY * pagePerLayer;
                     var p = pages[pageIndex];
                     int newLocalX = x- (pagePerLayer + offsetX);
                     p.gx = layerMinX + newLocalX;
                     AddLoadPadge(p);
                  }
               }
            }
            
            if (offsetY >= 0)
            {
               for (int y = 0; y < offsetY; y++)
               {
                  for (int x = 0; x < pagePerLayer; x++)
                  {
                     int localX = (x + layer.rectOffset.x) % pagePerLayer;
                     int localY = (y + layer.rectOffset.y) % pagePerLayer;
                     int pageIndex = localX + localY * pagePerLayer;
                     var p = pages[pageIndex];
                     int newLocalY = pagePerLayer - offsetY + y;
                     p.gy = layerMinY + newLocalY;
                     AddLoadPadge(p);
                  }
               }
            }
            else // offSetY <= 0
            {
               for (int y = pagePerLayer + offsetY; y < pagePerLayer; y++)
               {
                  for (int x = 0; x < pagePerLayer; x++)
                  {
                     int localX = (x + layer.rectOffset.x) % pagePerLayer; 
                     int localY = (y + layer.rectOffset.y) % pagePerLayer;
                     int pageIndex = localX + localY * pagePerLayer;
                     var p = pages[pageIndex];
                     int newLocalY =  y- (pagePerLayer + offsetY); 
                     p.gy = layerMinY + newLocalY;
                     AddLoadPadge(p);
                  }
               }
            }

            if (!isInit)
            {
               layer.rectOffset.x = 0;
               layer.rectOffset.y = 0;
            }
            else
            {
               layer.rectOffset.x += offsetX;
               layer.rectOffset.y += offsetY;
            }
            
            if(layer.rectOffset.x<0)
               layer.rectOffset.x = layer.rectOffset.x % pagePerLayer + pagePerLayer;
            if(layer.rectOffset.y<0)
               layer.rectOffset.y = layer.rectOffset.y % pagePerLayer + pagePerLayer;
            layer.prevRectXY = new RectInt(layerMinX, layerMinY,layerMaxX,layerMaxY);
          float pageMinPX = layerMinX * layer.pixelSize;
          float pageMinPY = layerMinY * layer.pixelSize;

          float pageMaxPX = (layerMaxX+1) * layer.pixelSize;
          float pageMaxPY = (layerMaxY+1) * layer.pixelSize;
          clipmapLayerRectArray[i] = new Vector4(pageMinPX, pageMinPY, pageMaxPX, pageMaxPY);
          float clipXS = 1f/ (layer.pixelSize * pagePerLayer);
          float clipYS = 1f/ (layer.pixelSize);
          float clipTX = -layerMinX / (float)pagePerLayer;
          float clipTY = -layerMinY / (float)pagePerLayer;
          clipmapLayerUVSTArray[i] = new Vector4(clipXS, clipYS, clipTX, clipTY);
          if (!anyLayerUpdate)
             anyLayerUpdate = true;
         }
      }

      if (anyLayerUpdate|| true)
      {
         var mat = terrain.materialTemplate;
         Shader.SetGlobalVectorArray(_CLIPMAP_LAYER_RECT_ARRAY, clipmapLayerRectArray);
         Shader.SetGlobalVectorArray(_CLIPMAP_LAYER_UVST_ARRAY, clipmapLayerUVSTArray);
      }
      if(!isInit)
         isInit = true;
   }
```

## 4.4 Indirection Texture 更新

### 4.4.1 CPU 构建间接表数据
每一层对应一个 Texture2DArray 切片：

```csharp
// 构建当前 Layer 的间接贴图数据
Color[] pixels = new Color[pageCount * pageCount];

for (int y = 0; y < pageCount; y++)
{
    for (int x = 0; x < pageCount; x++)
    {
        Page p = layer.pages[x, y];

        if (p.isValid)
        {
            // R: physicalTileX
            // G: physicalTileY
            // B: mipLevel
            // A: valid flag
            pixels[x + y * pageCount] = new Color(
                p.physicalTileX / 255f,
                p.physicalTileY / 255f,
                mipLevel / 255f,
                1
            );
        }
        else
        {
            pixels[x + y * pageCount] = Color.black;
        }
    }
}

indirectSlice.SetPixels(pixels);
indirectSlice.Apply(false);
```

### 4.4.2 多线程更新（Job System）
为避免主线程卡顿，用 Job 并行填充间接表：

```csharp
struct BuildIndirectJob : IJobParallelFor
{
    public int pageCount;
    public int mipLevel;
    public NativeArray<Page> pages;
    public NativeArray<Color> output;

    public void Execute(int index)
    {
        Page p = pages[index];
        if (p.isValid)
        {
            output[index] = new Color(
                p.physicalTileX / 255f,
                p.physicalTileY / 255f,
                mipLevel / 255f,
                1
            );
        }
        else
        {
            output[index] = Color.black;
        }
    }
}
```

## 4.5 Shader 侧 Clipmap 采样实现

### 4.5.1 计算 Mip 与 Layer
```hlsl
float ComputeMipLevel(float2 uv, float2 dx, float2 dy)
{
    float d = max(dot(dx, dx), dot(dy, dy));
    return 0.5 * log2(d) + _MipBias;
}
```

### 4.5.2 定位 Layer 与 Page UV
根据 UV 找到属于哪一层、以及在层内的相对位置：

```hlsl
float2 GetLayerUV(float2 uv, int mip, out float2 pageUV)
{
    float scale = 1 << mip;
    float2 virtualPos = uv * _VirtualSize / scale;

    float2 center = _ClipmapCenter[mip];
    float2 localPos = virtualPos - center;

    float halfSize = _PageCount * 0.5f;
    float2 layerUV = localPos + halfSize;

    pageUV = frac(layerUV);
    return floor(layerUV) / _PageCount;
}
```

### 4.5.3 采样 Indirection + Physical Texture
```hlsl
half4 SampleClipmap(float2 uv)
{
    float2 dx = ddx(uv * _VirtualSize);
    float2 dy = ddy(uv * _VirtualSize);
    float mip = ComputeMipLevel(uv, dx, dy);
    mip = clamp(mip, 0, _LayerCount - 1);

    float2 pageUV;
    float2 layerUV = GetLayerUV(uv, (int)mip, pageUV);

    // 采样间接表
    float4 indirect = SAMPLE_TEXTURE2D_ARRAY_LOD(
        _IndirectTexture,
        sampler_IndirectTexture,
        layerUV,
        (int)mip,
        0
    );

    if (indirect.a < 0.5)
        return 0;

    // 物理贴图坐标
    int2 physicalTile = int2(indirect.r * 255, indirect.g * 255);
    float2 physicalUV = (physicalTile + pageUV) * _PhysicalTileSize;

    return SAMPLE_TEXTURE2D(_PhysicalTexture, sampler_PhysicalTexture, physicalUV);
}
```

## 4.6 物理页管理（LRU）
与 RVT 类似，但更简单：
- 物理纹理大小固定。
- 采用环形复用，不需要复杂淘汰。
- 新 Page 直接覆盖最旧的 Tile。

```csharp
void AllocatePhysicalTile(Page page)
{
    // 简单循环分配
    currentTileIndex = (currentTileIndex + 1) % totalTiles;

    int tx = currentTileIndex % tileCountX;
    int ty = currentTileIndex / tileCountX;

    page.physicalTileX = tx;
    page.physicalTileY = ty;
    page.isValid = true;
}
```

---

如果你需要，我可以再把**这一段单独做成「可直接粘贴进 Word、带代码块格式、无多余内容」的纯净版本**。

# 五、纹理过滤与压缩优化
## 5.1 纹理过滤：解决采样错误与插值问题
### 5.1.1 双线插值：Page边界采样优化
- 问题：Physical Texture中多个Page相邻，采样边界时易错误采样到隔壁Page；
- 解决方案：**UV缩放偏移**，生成Page时缩小UV，采样时放大UV，避开边界像素；

**核心代码（HLSL）**
```hlsl
// 生成Page时：缩小UV，避开边界
float2 scalePadding = ((_BlitPaddingSize.xy + float(_BlitPaddingSize.z)) / _BlitPaddingSize.xy);
float2 offsetPadding = (float(_BlitPaddingSize.z) / 2.0) / (_BlitPaddingSize.xy + _BlitPaddingSize.z);
uv = (uv - offsetPadding) * scalePadding;

// 采样时：放大UV，恢复原始区域
float2 scalePadding = ((_BlitPaddingSize.xy + float(_BlitPaddingSize.z)) / _BlitPaddingSize.xy);
float2 offsetPadding = (float(_BlitPaddingSize.z) / 2.0) / (_BlitPaddingSize.xy + _BlitPaddingSize.z);
uv = uv / scalePadding + offsetPadding;
```

### 5.1.2 三线性插值：Mipmap间平滑过渡
三线性插值为**Mipmap层级间的插值**，实现两种方案，可根据性能需求选择：
#### 方案1：Dither噪点采样（高性能）
- 原理：基于随机噪点选择相邻Mip级，省性能但存在轻微噪点，可配合TAA（时间抗锯齿）消除；
- 核心：使用`InterLeavedGradientNoise`生成随机值，判断采样Mip0或Mip1。

#### 方案2：双次采样插值（高质量）
- 原理：分别采样当前Mip级和下一级Mip的虚拟纹理，根据`mipFrac`（插值系数）加权混合；
- 优点：过渡平滑无噪点；
- 缺点：双倍采样开销，性能略低。

**核心代码（HLSL）- 双次采样插值**
```hlsl
#ifdef _MANUAL_TRILINEAR
    // 采样下一级Mip的Indirection Texture
    float4 physicalData2 = SAMPLE_TEXTURE2D_LOD(_VTIndirectTex, sampler_VTIndirectTex, uv, nextMip) * 255.5;
    float2 physicalUV2 = ComputePhysicalUV(physicalData2, px);
    // 采样下一级Mip的物理纹理
    float4 color2 = SAMPLE_TEXTURE2D_ARRAY_LOD(_VTDiffuse, sampler_VTDiffuse, physicalUV2, physicalData2.w, 0);
    #ifdef _NORMALMAP
        // 法线插值
        normal = Lerp(normal, SAMPLE_TEXTURE2D_ARRAY_LOD(_VTNormal, sampler_VTNormal, physicalUV2, physicalData2.w, 0).xyz *2.0-1.0, mipFrac);
        normal = normalize(normal);
    #endif
    // 颜色加权混合
    color = Lerp(color, color2, mipFrac);
#endif
```

### 5.1.3 各项异性过滤（TODO）
暂未实现，可基于GPU的各项异性过滤接口扩展，提升斜视角下的纹理采样质量。

## 5.2 VT压缩：GPU端实时纹理压缩
### 5.2.1 压缩优势
- 采用**TextureArray格式**，仅对更新过的切片进行压缩，提升压缩效率；
- 降低Physical Texture的显存占用，提升渲染带宽；
- 适配不同平台的压缩格式（BC7/ETC2）。

### 5.2.2 压缩实现
- 核心：基于**UE源码的ETCCompressionCommon.ush/BCCompressionCommon.ush**，在GPU端通过Pixel Shader实现**4x4块压缩**；
- 支持格式：BC7（PC/主机）、ETC2_RGBA8/ETC2_RGB（移动平台）；
- 步骤：1. 创建临时RenderTexture存储压缩中间数据；2. 用压缩Shader对4x4像素块进行压缩；3. 将压缩结果复制到最终的Physical Texture。

**核心代码（C#）- 压缩类**
```csharp
public class GPUTextureCompress
{
    private Material m_CompressMaterial;
    private GraphicsFormat tempBufferFormat;
    private int passIndex;
    private TextureFormat format;

    public GPUTextureCompress(TextureFormat format)
    {
        this.format = format;
        // 根据平台选择压缩Shader
        switch (format)
        {
            case TextureFormat.BC7:
                m_CompressMaterial= new Material(Shader.Find("Hidden/GPUCompress/BC7"));
                tempBufferFormat = GraphicsFormat.R32G32B32A32_UInt;
                passIndex=0;
                break;
            case TextureFormat.ETC2_RGBA8:
                m_CompressMaterial = new Material(Shader.Find("Hidden/GPUCompress/ETC2"));
                tempBufferFormat = GraphicsFormat.R32G32B32A32_UInt;
                passIndex =0;
                break;
            case TextureFormat.ETC2_RGB:
                m_CompressMaterial = new Material(Shader.Find("Hidden/GPUCompress/ETC2"));
                tempBufferFormat = GraphicsFormat.R32G32_UInt;
                passIndex=1;
                break;
        }
    }

    // 4x4块压缩核心方法
    public void Compress4x4(CommandBuffer cmd, Texture sourceRT, Texture outputTexture, bool isTextureArray = false, int sliceIndex=0)
    {
        int blockSize=4; 
        int compressedWidth = sourceRT.width / blockSize;
        int compressedHeight = sourceRT.height / blockSize; 
        // 设置压缩Shader参数
        if (isTextureArray)
        {
            cmd.SetGlobalTexture("_CompressSourceArray", sourceRT); 
            cmd.SetGlobalFloat("_CompressSliceIndex", sliceIndex);
            cmd.EnableShaderKeyword("_TEX_ARRAY");
        }
        else
        {
            cmd.DisableShaderKeyword("_TEX_ARRAY");
            cmd.SetGlobalTexture("_CompressSource", sourceRT);
        }
        // 创建临时RT存储压缩中间数据
        int rtID = Shader.PropertyToID("CompressTempBuffer");
        cmd.GetTemporaryRT(rtID, compressedWidth, compressedHeight, 0, FilterMode.Point, tempBufferFormat);
        cmd.SetRenderTarget(rtID, RenderBufferLoadAction.DontCare, RenderBufferStoreAction.Store);
        cmd.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
        // 绘制压缩Shader，执行4x4块压缩
        cmd.DrawMesh(RenderingUtils.fullscreenMesh, Matrix4x4.identity, m_CompressMaterial, 0, passIndex); 
        // 将压缩结果复制到输出纹理
        cmd.CopyTexture(sourceRT: rtID, sourceElement: 0, sourceMip:0, 
                        destTexture: outputTexture, destElement: sliceIndex, destMip: 0);
        // 释放临时RT
        cmd.ReleaseTemporaryRT(rtID);
    }
}
```

# 六、总结与拓展
## 6.1 核心价值
1. **SVT**：解决已有超大纹理的内存压力，离线分块、按需加载；
2. **RVT**：优化实时生成纹理（如地形）的渲染性能，缓存混合结果，减少重复计算；
3. **Clipmap Texture**：无延迟、轻量级，适配低端设备/对延迟敏感的场景；
4. 整体方案：实现了**超大纹理的高效管理**，兼顾性能、内存与渲染质量。

## 6.2 工程难点
1. 异步回读的**延迟处理**：避免Page缺失导致的渲染错误；
2. LRU算法的**高效实现**：减少物理页的频繁替换，提升缓存命中率；
3. 多Mip级的**映射一致性**：确保高级Mip与低级Mip的Page映射无冲突；
4. 性能与质量的**平衡**：如降采样的信息丢失、过滤方案的选择。

## 6.3 拓展方向
1. **SVT实现**：将超大纹理离线切割为Page，打包为Assetbundle，运行时通过`LoadObject("page_N")`按需加载；
2. **各项异性过滤**：基于GPU接口实现，提升斜视角采样质量；
3. **多线程优化**：进一步利用Unity Job System和Burst编译器，提升CPU端的Page管理效率；
4. **跨平台适配**：针对移动/主机/PC平台，优化压缩格式、Page大小、物理纹理分辨率。

## 6.4 参考资料
1. GPU Pro1：Virtual Texture Mapping
2. GPU Pro7：Adaptive Virtual Textures
3. Terrain Rendering in 'Far Cry 5'
4. Terrain in Battlefield3
5. Chen Ka - AdaptiveVirtualTexture
6. The Clipmap: A Virtual Mipmap
7. Software-Virtual-Textures
8. Virtual Texture（虚拟纹理）的理解和应用 | Epic 李文磊

---**
using Borealis.Vulkan;

namespace Sandbox.VR.OpenXR;

/// <summary>
/// One eye's swap chain: images the runtime owns and shows, each added to Borealis.Vulkan's device as an external texture
/// the eye's frame is copied into. A depth swap chain takes the eye's depth, for the compositor's reprojection.
/// </summary>
internal sealed unsafe class XrSwapchain : IDisposable
{
	// sRGB 8-bit colour, so the compositor decodes the gamma-encoded pixels the engine writes. Each with the engine format
	// of the same channel order
	static readonly (Format Texture, ImageFormat Eye)[] ColourFormats = [(Format.RGBA8Srgb, ImageFormat.RGBA8888), (Format.BGRA8Srgb, ImageFormat.BGRA8888)];

	// 32-bit float depth, as Borealis draws it, so the eye's depth is copied in as it is
	static readonly (Format Texture, ImageFormat Eye)[] DepthFormats = [(Format.D32Float, ImageFormat.D32)];

	readonly XrInstanceApi api;
	readonly Device device;

	public ulong Handle { get; private set; }
	public Vector2Int Size { get; }

	/// <summary>The engine format the eye renders in, with the swap chain's channel order, so the copy is bit for bit.</summary>
	public ImageFormat EyeFormat { get; }

	public bool IsDepth { get; }

	TextureHandle[] images = [];

	/// <summary>The image acquired and waited for this frame, or -1.</summary>
	int acquired = -1;

	public XrSwapchain( XrInstanceApi api, ulong session, Device device, Vector2Int size, string name, bool depth = false )
	{
		this.api = api;
		this.device = device;
		Size = size;
		IsDepth = depth;

		var (textureFormat, eyeFormat) = ChooseFormat( session, depth );
		EyeFormat = eyeFormat;

		var info = new XrSwapchainCreateInfo
		{
			type = XrStructureType.SwapchainCreateInfo,
			usageFlags = depth
				? XrConst.SwapchainUsageDepthStencilAttachment | XrConst.SwapchainUsageTransferDst
				: XrConst.SwapchainUsageColorAttachment | XrConst.SwapchainUsageTransferDst | XrConst.SwapchainUsageSampled,
			format = Device.NativeFormatOf( textureFormat ),
			sampleCount = 1,
			width = (uint)size.x,
			height = (uint)size.y,
			faceCount = 1,
			arraySize = 1,
			mipCount = 1,
		};

		ulong swapchain = 0;
		var result = api.xrCreateSwapchain( session, &info, &swapchain );
		result.Check( "xrCreateSwapchain" );
		Handle = swapchain;

		try
		{
			uint count = 0;
			result = api.xrEnumerateSwapchainImages( Handle, 0, &count, null );
			result.Check( "xrEnumerateSwapchainImages" );

			var vkImages = new XrSwapchainImageVulkanKHR[count];
			for ( var i = 0; i < count; i++ ) vkImages[i].type = XrStructureType.SwapchainImageVulkanKHR;
			fixed ( XrSwapchainImageVulkanKHR* p = vkImages )
			{
				result = api.xrEnumerateSwapchainImages( Handle, count, &count, p );
				result.Check( "xrEnumerateSwapchainImages" );
			}

			var textureInfo = TextureInfo.Texture2D( size.x, size.y, textureFormat, name: name );
			textureInfo.Usage = depth ? TextureUsage.DepthTarget | TextureUsage.CopyDestination : TextureUsage.ColorTarget | TextureUsage.CopyDestination | TextureUsage.Sampled;

			images = new TextureHandle[count];
			for ( var i = 0; i < count; i++ ) images[i] = device.AddExternalImage( vkImages[i].image, textureInfo );
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	(Format Texture, ImageFormat Eye) ChooseFormat( ulong session, bool depth )
	{
		uint count = 0;
		var result = api.xrEnumerateSwapchainFormats( session, 0, &count, null );
		result.Check( "xrEnumerateSwapchainFormats" );

		var formats = stackalloc long[(int)count];
		result = api.xrEnumerateSwapchainFormats( session, count, &count, formats );
		result.Check( "xrEnumerateSwapchainFormats" );

		// The runtime lists what it prefers first
		var candidates = depth ? DepthFormats : ColourFormats;
		for ( var i = 0; i < count; i++ )
		{
			foreach ( var candidate in candidates )
			{
				if ( formats[i] == Device.NativeFormatOf( candidate.Texture ) ) return candidate;
			}
		}

		if ( depth ) throw new XrException( "xrEnumerateSwapchainFormats (no 32-bit float depth format)", XrResult.ErrorSwapchainFormatUnsupported );
		throw new XrException( "xrEnumerateSwapchainFormats (no 8-bit sRGB colour format)", XrResult.ErrorSwapchainFormatUnsupported );
	}

	/// <summary>
	/// Acquire the next image and wait until the runtime is done reading it. Runs on the render thread with the graphics
	/// queue held: the runtime may use it.
	/// </summary>
	public bool Acquire( out TextureHandle image )
	{
		image = default;

		var acquireInfo = new XrSwapchainImageAcquireInfo { type = XrStructureType.SwapchainImageAcquireInfo };
		uint index = 0;
		var result = api.xrAcquireSwapchainImage( Handle, &acquireInfo, &index );
		if ( !result.Report( "xrAcquireSwapchainImage" ) ) return false;

		var waitInfo = new XrSwapchainImageWaitInfo { type = XrStructureType.SwapchainImageWaitInfo, timeout = XrConst.InfiniteDuration };
		result = api.xrWaitSwapchainImage( Handle, &waitInfo );
		acquired = (int)index;
		if ( !result.Report( "xrWaitSwapchainImage" ) )
		{
			Release();
			return false;
		}

		image = images[index];
		return true;
	}

	/// <summary>Give the acquired image back, once what writes it has been submitted.</summary>
	public void Release()
	{
		if ( acquired < 0 ) return;
		acquired = -1;

		var info = new XrSwapchainImageReleaseInfo { type = XrStructureType.SwapchainImageReleaseInfo };
		var result = api.xrReleaseSwapchainImage( Handle, &info );
		result.Report( "xrReleaseSwapchainImage" );
	}

	/// <summary>The whole image, as a projection layer's view takes it.</summary>
	public XrSwapchainSubImage SubImage => new()
	{
		swapchain = Handle,
		imageRect = new XrRect2Di { extent = new XrExtent2Di { width = Size.x, height = Size.y } },
	};

	/// <summary>Let the images and the swap chain go. The caller makes sure the GPU is done with them.</summary>
	public void Dispose()
	{
		foreach ( var image in images ) device.RemoveExternalImage( image );
		images = [];

		if ( Handle != 0 ) api.xrDestroySwapchain( Handle );
		Handle = 0;
	}
}

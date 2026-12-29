using Brutal.VulkanApi;
using Brutal.VulkanApi.Vma;

namespace RimClone.Engine.Graphics;

internal sealed unsafe partial class VulkanTerrainRenderer
{
    private (VkImage Image, VmaAllocation Allocation, VkImageView View) CreateDepthResources()
    {
        VkImageCreateInfo imageInfo = new()
        {
            ImageType = VkImageType._2D,
            Format = VkFormat.D32SFloat,
            Extent = new VkExtent3D
            {
                Width = _extent.Width,
                Height = _extent.Height,
                Depth = 1
            },
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = VkSampleCountFlags._1Bit,
            Tiling = VkImageTiling.Optimal,
            Usage = VkImageUsageFlags.DepthStencilAttachmentBit,
            SharingMode = VkSharingMode.Exclusive,
            InitialLayout = VkImageLayout.Undefined
        };

        VkResult result = _allocator.CreateImage(
            imageInfo,
            new VmaAllocationCreateInfo { Usage = VmaMemoryUsage.Auto },
            out VkImage image,
            out VmaAllocation allocation,
            out _);

        if (result != VkResult.Success)
            throw new InvalidOperationException($"VMA depth image allocation failed: {result}.");

        VkImageSubresourceRange range = new()
        {
            AspectMask = VkImageAspectFlags.DepthBit,
            LevelCount = 1,
            LayerCount = 1
        };

        VkImageView view = _device.CreateImageView(
            new VkImageViewCreateInfo
            {
                Image = image,
                ViewType = VkImageViewType._2D,
                Format = VkFormat.D32SFloat,
                SubresourceRange = range
            },
            null);

        return (image, allocation, view);
    }

    private VkRenderPass CreateRenderPass()
    {
        VkAttachmentDescription* attachments = stackalloc VkAttachmentDescription[2];

        attachments[0] = new VkAttachmentDescription
        {
            Format = _colorFormat,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.Store,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.PresentSrcKHR
        };

        attachments[1] = new VkAttachmentDescription
        {
            Format = VkFormat.D32SFloat,
            Samples = VkSampleCountFlags._1Bit,
            LoadOp = VkAttachmentLoadOp.Clear,
            StoreOp = VkAttachmentStoreOp.DontCare,
            StencilLoadOp = VkAttachmentLoadOp.DontCare,
            StencilStoreOp = VkAttachmentStoreOp.DontCare,
            InitialLayout = VkImageLayout.Undefined,
            FinalLayout = VkImageLayout.DepthStencilAttachmentOptimal
        };

        VkAttachmentReference colorReference = new()
        {
            Attachment = 0,
            Layout = VkImageLayout.ColorAttachmentOptimal
        };

        VkAttachmentReference depthReference = new()
        {
            Attachment = 1,
            Layout = VkImageLayout.DepthStencilAttachmentOptimal
        };

        VkSubpassDescription subpass = new()
        {
            PipelineBindPoint = VkPipelineBindPoint.Graphics,
            ColorAttachmentCount = 1,
            ColorAttachments = &colorReference,
            DepthStencilAttachment = &depthReference
        };

        VkSubpassDependency dependency = new()
        {
            SrcSubpass = VK.SUBPASS_EXTERNAL,
            DstSubpass = 0,
            SrcStageMask =
                VkPipelineStageFlags.ColorAttachmentOutputBit |
                VkPipelineStageFlags.EarlyFragmentTestsBit,
            DstStageMask =
                VkPipelineStageFlags.ColorAttachmentOutputBit |
                VkPipelineStageFlags.EarlyFragmentTestsBit,
            SrcAccessMask = VkAccessFlags.None,
            DstAccessMask =
                VkAccessFlags.ColorAttachmentWriteBit |
                VkAccessFlags.DepthStencilAttachmentWriteBit,
            DependencyFlags = VkDependencyFlags.None
        };

        return _device.CreateRenderPass(
            new VkRenderPassCreateInfo
            {
                AttachmentCount = 2,
                Attachments = attachments,
                SubpassCount = 1,
                Subpasses = &subpass,
                DependencyCount = 1,
                Dependencies = &dependency
            },
            null);
    }

    private VkFramebuffer[] CreateFramebuffers(VkImageView depthView, VkImageView[] colorViews)
    {
        VkFramebuffer[] framebuffers = new VkFramebuffer[colorViews.Length];
        VkImageView* attachments = stackalloc VkImageView[2];
        attachments[1] = depthView;

        for (int i = 0; i < framebuffers.Length; i++)
        {
            attachments[0] = colorViews[i];
            framebuffers[i] = _device.CreateFramebuffer(
                new VkFramebufferCreateInfo
                {
                    RenderPass = _renderPass,
                    AttachmentCount = 2,
                    Attachments = attachments,
                    Width = _extent.Width,
                    Height = _extent.Height,
                    Layers = 1
                },
                null);
        }

        return framebuffers;
    }
}

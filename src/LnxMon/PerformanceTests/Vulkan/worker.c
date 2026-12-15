#define _POSIX_C_SOURCE 200809L
#include <vulkan/vulkan.h>
#include <errno.h>
#include <poll.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <unistd.h>

#include "vertex.h"
#include "fragment.h"

enum { WIDTH = 512, HEIGHT = 288, TEXTURE_SIZE = 1024, GEOMETRY_VERTICES = 192 * 192 * 6 };
static const VkFormat format = VK_FORMAT_R8G8B8A8_UNORM;

typedef struct {
    VkPhysicalDevice handle;
    char key[VK_UUID_SIZE * 2 + 1];
    char pci[32];
    char name[VK_MAX_PHYSICAL_DEVICE_NAME_SIZE];
    uint32_t queue_family;
} Adapter;

typedef struct {
    VkImage handle;
    VkDeviceMemory memory;
    VkImageView view;
} Image;

static void check(VkResult result, const char *operation)
{
    if (result == VK_SUCCESS) return;
    fprintf(stderr, "%s failed (Vulkan error %d).\n", operation, result);
    exit(1);
}
#define CHECK(call) check((call), #call)

static double clock_seconds(void)
{
    struct timespec value;
    clock_gettime(CLOCK_MONOTONIC, &value);
    return (double)value.tv_sec + value.tv_nsec / 1e9;
}

static int parent_gone(void)
{
    struct pollfd input = { .fd = STDIN_FILENO, .events = POLLIN };
    return poll(&input, 1, 0) > 0 && input.revents != 0;
}

static int read_adapter(VkPhysicalDevice handle, Adapter *adapter)
{
    VkPhysicalDeviceIDProperties id = { .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES };
    VkPhysicalDeviceProperties2 properties = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, .pNext = &id
    };
    vkGetPhysicalDeviceProperties2(handle, &properties);
    if (properties.properties.apiVersion < VK_API_VERSION_1_3 ||
        (properties.properties.deviceType != VK_PHYSICAL_DEVICE_TYPE_DISCRETE_GPU &&
         properties.properties.deviceType != VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU &&
         properties.properties.deviceType != VK_PHYSICAL_DEVICE_TYPE_VIRTUAL_GPU))
        return 0;

    VkPhysicalDeviceVulkan13Features features13 = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES
    };
    VkPhysicalDeviceFeatures2 features = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, .pNext = &features13
    };
    vkGetPhysicalDeviceFeatures2(handle, &features);
    if (!features13.dynamicRendering) return 0;

    uint32_t count = 0;
    vkGetPhysicalDeviceQueueFamilyProperties(handle, &count, NULL);
    VkQueueFamilyProperties *queues = calloc(count, sizeof(*queues));
    if (!queues) return 0;
    vkGetPhysicalDeviceQueueFamilyProperties(handle, &count, queues);
    uint32_t family = 0;
    while (family < count && !(queues[family].queueFlags & VK_QUEUE_GRAPHICS_BIT)) ++family;
    free(queues);
    if (family == count) return 0;

    adapter->handle = handle;
    adapter->queue_family = family;
    for (unsigned i = 0; i < VK_UUID_SIZE; ++i)
        snprintf(adapter->key + i * 2, 3, "%02x", id.deviceUUID[i]);
    snprintf(adapter->name, sizeof(adapter->name), "%s", properties.properties.deviceName);
    for (char *c = adapter->name; *c; ++c)
        if (*c == '\t' || *c == '\n' || *c == '\r') *c = ' ';

    adapter->pci[0] = 0;
    count = 0;
    if (vkEnumerateDeviceExtensionProperties(handle, NULL, &count, NULL) != VK_SUCCESS) return 1;
    VkExtensionProperties *extensions = calloc(count, sizeof(*extensions));
    if (!extensions) return 1;
    if (vkEnumerateDeviceExtensionProperties(handle, NULL, &count, extensions) == VK_SUCCESS)
        for (uint32_t i = 0; i < count; ++i)
        {
            if (strcmp(extensions[i].extensionName, VK_EXT_PCI_BUS_INFO_EXTENSION_NAME)) continue;
            VkPhysicalDevicePCIBusInfoPropertiesEXT pci = {
                .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PCI_BUS_INFO_PROPERTIES_EXT
            };
            id.pNext = &pci;
            vkGetPhysicalDeviceProperties2(handle, &properties);
            snprintf(adapter->pci, sizeof(adapter->pci), "%04x:%02x:%02x.%x",
                     pci.pciDomain, pci.pciBus, pci.pciDevice, pci.pciFunction);
            break;
        }
    free(extensions);
    return 1;
}

static Image make_image(VkDevice device, VkPhysicalDevice adapter, uint32_t width, uint32_t height, VkImageUsageFlags usage)
{
    Image image = {0};
    VkImageCreateInfo create = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_CREATE_INFO, .imageType = VK_IMAGE_TYPE_2D,
        .format = format, .extent = {width, height, 1}, .mipLevels = 1, .arrayLayers = 1,
        .samples = VK_SAMPLE_COUNT_1_BIT, .tiling = VK_IMAGE_TILING_OPTIMAL, .usage = usage
    };
    CHECK(vkCreateImage(device, &create, NULL, &image.handle));
    VkMemoryRequirements requirements;
    vkGetImageMemoryRequirements(device, image.handle, &requirements);
    VkPhysicalDeviceMemoryProperties memory;
    vkGetPhysicalDeviceMemoryProperties(adapter, &memory);
    uint32_t type = 0;
    while (type < memory.memoryTypeCount &&
           (!(requirements.memoryTypeBits & (1u << type)) ||
            !(memory.memoryTypes[type].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT))) ++type;
    if (type == memory.memoryTypeCount) check(VK_ERROR_OUT_OF_DEVICE_MEMORY, "Find local image memory");
    VkMemoryAllocateInfo allocation = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = requirements.size, .memoryTypeIndex = type
    };
    CHECK(vkAllocateMemory(device, &allocation, NULL, &image.memory));
    CHECK(vkBindImageMemory(device, image.handle, image.memory, 0));
    VkImageViewCreateInfo view = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_VIEW_CREATE_INFO, .image = image.handle,
        .viewType = VK_IMAGE_VIEW_TYPE_2D, .format = format, .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}
    };
    CHECK(vkCreateImageView(device, &view, NULL, &image.view));
    return image;
}

static void free_image(VkDevice device, Image image)
{
    vkDestroyImageView(device, image.view, NULL);
    vkDestroyImage(device, image.handle, NULL);
    vkFreeMemory(device, image.memory, NULL);
}

static void transition(VkCommandBuffer command, VkImage image, VkImageLayout from, VkImageLayout to,
                       VkPipelineStageFlags source_stage, VkPipelineStageFlags target_stage,
                       VkAccessFlags source_access, VkAccessFlags target_access)
{
    VkImageMemoryBarrier barrier = {
        .sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER, .oldLayout = from, .newLayout = to,
        .srcAccessMask = source_access, .dstAccessMask = target_access,
        .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED, .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
        .image = image, .subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1}
    };
    vkCmdPipelineBarrier(command, source_stage, target_stage, 0, 0, NULL, 0, NULL, 1, &barrier);
}

static VkShaderModule shader(VkDevice device, const uint32_t *code, size_t length)
{
    VkShaderModuleCreateInfo create = {
        .sType = VK_STRUCTURE_TYPE_SHADER_MODULE_CREATE_INFO, .codeSize = length, .pCode = code
    };
    VkShaderModule module;
    CHECK(vkCreateShaderModule(device, &create, NULL, &module));
    return module;
}

static VkPipeline make_pipeline(VkDevice device, VkPipelineLayout layout)
{
    VkShaderModule vertex = shader(device, vertex_code, sizeof(vertex_code));
    VkShaderModule fragment = shader(device, fragment_code, sizeof(fragment_code));
    VkPipelineShaderStageCreateInfo stages[] = {
        {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_VERTEX_BIT,
         .module = vertex, .pName = "main"},
        {.sType = VK_STRUCTURE_TYPE_PIPELINE_SHADER_STAGE_CREATE_INFO, .stage = VK_SHADER_STAGE_FRAGMENT_BIT,
         .module = fragment, .pName = "main"}
    };
    VkPipelineVertexInputStateCreateInfo input = {.sType = VK_STRUCTURE_TYPE_PIPELINE_VERTEX_INPUT_STATE_CREATE_INFO};
    VkPipelineInputAssemblyStateCreateInfo assembly = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_INPUT_ASSEMBLY_STATE_CREATE_INFO,
        .topology = VK_PRIMITIVE_TOPOLOGY_TRIANGLE_LIST
    };
    VkViewport viewport = {0, 0, WIDTH, HEIGHT, 0, 1};
    VkRect2D scissor = {{0, 0}, {WIDTH, HEIGHT}};
    VkPipelineViewportStateCreateInfo viewport_state = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_VIEWPORT_STATE_CREATE_INFO, .viewportCount = 1, .pViewports = &viewport,
        .scissorCount = 1, .pScissors = &scissor
    };
    VkPipelineRasterizationStateCreateInfo raster = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_RASTERIZATION_STATE_CREATE_INFO, .lineWidth = 1
    };
    VkPipelineMultisampleStateCreateInfo samples = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_MULTISAMPLE_STATE_CREATE_INFO, .rasterizationSamples = VK_SAMPLE_COUNT_1_BIT
    };
    VkPipelineColorBlendAttachmentState attachment = {.colorWriteMask = 0xf};
    VkPipelineColorBlendStateCreateInfo blend = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_COLOR_BLEND_STATE_CREATE_INFO, .attachmentCount = 1, .pAttachments = &attachment
    };
    VkPipelineRenderingCreateInfo rendering = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_RENDERING_CREATE_INFO, .colorAttachmentCount = 1, .pColorAttachmentFormats = &format
    };
    VkGraphicsPipelineCreateInfo create = {
        .sType = VK_STRUCTURE_TYPE_GRAPHICS_PIPELINE_CREATE_INFO, .pNext = &rendering, .stageCount = 2, .pStages = stages,
        .pVertexInputState = &input, .pInputAssemblyState = &assembly, .pViewportState = &viewport_state,
        .pRasterizationState = &raster, .pMultisampleState = &samples, .pColorBlendState = &blend, .layout = layout
    };
    VkPipeline pipeline;
    CHECK(vkCreateGraphicsPipelines(device, VK_NULL_HANDLE, 1, &create, NULL, &pipeline));
    vkDestroyShaderModule(device, fragment, NULL);
    vkDestroyShaderModule(device, vertex, NULL);
    return pipeline;
}

enum { preview_width = WIDTH / 2, preview_height = HEIGHT / 2, preview_bytes = preview_width * preview_height * 4 };

static void publish_preview(const unsigned char *pixels)
{
    static const char alphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    unsigned char frame[preview_bytes];
    for (int y = 0; y < preview_height; ++y)
        for (int x = 0; x < preview_width; ++x)
            memcpy(frame + 4 * (y * preview_width + x), pixels + 4 * (2 * y * WIDTH + 2 * x), 4);

    char encoded[2 + preview_bytes / 3 * 4 + 1] = {'P', '\t'};
    for (int from = 0, to = 2; from < preview_bytes; from += 3, to += 4)
    {
        unsigned value = ((unsigned)frame[from] << 16) | ((unsigned)frame[from + 1] << 8) | frame[from + 2];
        encoded[to] = alphabet[value >> 18];
        encoded[to + 1] = alphabet[(value >> 12) & 63];
        encoded[to + 2] = alphabet[(value >> 6) & 63];
        encoded[to + 3] = alphabet[value & 63];
    }
    encoded[sizeof(encoded) - 1] = '\n';
    fwrite(encoded, 1, sizeof(encoded), stdout);
    fflush(stdout);
}

static int run(Adapter adapter, long duration, int preview)
{
    float priority = 1;
    VkDeviceQueueCreateInfo queue_create = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO, .queueFamilyIndex = adapter.queue_family,
        .queueCount = 1, .pQueuePriorities = &priority
    };
    VkPhysicalDeviceVulkan13Features features = {
        .sType = VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES, .dynamicRendering = VK_TRUE
    };
    VkDeviceCreateInfo create = {
        .sType = VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, .pNext = &features,
        .queueCreateInfoCount = 1, .pQueueCreateInfos = &queue_create
    };
    VkDevice device;
    CHECK(vkCreateDevice(adapter.handle, &create, NULL, &device));
    VkQueue queue;
    vkGetDeviceQueue(device, adapter.queue_family, 0, &queue);
    Image target = make_image(device, adapter.handle, WIDTH, HEIGHT,
                              VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | (preview ? VK_IMAGE_USAGE_TRANSFER_SRC_BIT : 0));
    Image texture = make_image(device, adapter.handle, TEXTURE_SIZE, TEXTURE_SIZE,
                               VK_IMAGE_USAGE_SAMPLED_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT);
    VkSamplerCreateInfo sampler_create = { .sType = VK_STRUCTURE_TYPE_SAMPLER_CREATE_INFO };
    VkSampler sampler;
    CHECK(vkCreateSampler(device, &sampler_create, NULL, &sampler));

    VkDescriptorSetLayoutBinding binding = {
        .descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, .descriptorCount = 1,
        .stageFlags = VK_SHADER_STAGE_FRAGMENT_BIT
    };
    VkDescriptorSetLayoutCreateInfo set_create = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_LAYOUT_CREATE_INFO, .bindingCount = 1, .pBindings = &binding
    };
    VkDescriptorSetLayout set_layout;
    CHECK(vkCreateDescriptorSetLayout(device, &set_create, NULL, &set_layout));
    VkDescriptorPoolSize pool_size = {VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, 1};
    VkDescriptorPoolCreateInfo pool_create = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_POOL_CREATE_INFO, .maxSets = 1, .poolSizeCount = 1,
        .pPoolSizes = &pool_size
    };
    VkDescriptorPool descriptor_pool;
    CHECK(vkCreateDescriptorPool(device, &pool_create, NULL, &descriptor_pool));
    VkDescriptorSetAllocateInfo set_allocate = {
        .sType = VK_STRUCTURE_TYPE_DESCRIPTOR_SET_ALLOCATE_INFO, .descriptorPool = descriptor_pool,
        .descriptorSetCount = 1, .pSetLayouts = &set_layout
    };
    VkDescriptorSet descriptor;
    CHECK(vkAllocateDescriptorSets(device, &set_allocate, &descriptor));
    VkDescriptorImageInfo texture_descriptor = {sampler, texture.view, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL};
    VkWriteDescriptorSet write = {
        .sType = VK_STRUCTURE_TYPE_WRITE_DESCRIPTOR_SET, .dstSet = descriptor, .descriptorCount = 1,
        .descriptorType = VK_DESCRIPTOR_TYPE_COMBINED_IMAGE_SAMPLER, .pImageInfo = &texture_descriptor
    };
    vkUpdateDescriptorSets(device, 1, &write, 0, NULL);
    VkPushConstantRange push = {VK_SHADER_STAGE_VERTEX_BIT | VK_SHADER_STAGE_FRAGMENT_BIT, 0, 8};
    VkPipelineLayoutCreateInfo layout_create = {
        .sType = VK_STRUCTURE_TYPE_PIPELINE_LAYOUT_CREATE_INFO, .setLayoutCount = 1, .pSetLayouts = &set_layout,
        .pushConstantRangeCount = 1, .pPushConstantRanges = &push
    };
    VkPipelineLayout layout;
    CHECK(vkCreatePipelineLayout(device, &layout_create, NULL, &layout));
    VkPipeline pipeline = make_pipeline(device, layout);

    VkCommandPoolCreateInfo commands_create = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO, .queueFamilyIndex = adapter.queue_family
    };
    VkCommandPool commands;
    CHECK(vkCreateCommandPool(device, &commands_create, NULL, &commands));
    VkCommandBufferAllocateInfo command_allocate = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO, .commandPool = commands, .commandBufferCount = 1
    };
    VkCommandBuffer command;
    CHECK(vkAllocateCommandBuffers(device, &command_allocate, &command));
    VkFenceCreateInfo fence_create = { .sType = VK_STRUCTURE_TYPE_FENCE_CREATE_INFO };
    VkFence fence;
    CHECK(vkCreateFence(device, &fence_create, NULL, &fence));
    VkCommandBufferBeginInfo begin = {
        .sType = VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO, .flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT
    };
    VkSubmitInfo submit = {
        .sType = VK_STRUCTURE_TYPE_SUBMIT_INFO, .commandBufferCount = 1, .pCommandBuffers = &command
    };
    VkRenderingAttachmentInfo color = {
        .sType = VK_STRUCTURE_TYPE_RENDERING_ATTACHMENT_INFO, .imageView = target.view,
        .imageLayout = VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, .loadOp = VK_ATTACHMENT_LOAD_OP_DONT_CARE,
        .storeOp = VK_ATTACHMENT_STORE_OP_STORE
    };
    VkRenderingInfo render = {
        .sType = VK_STRUCTURE_TYPE_RENDERING_INFO, .renderArea = {{0, 0}, {WIDTH, HEIGHT}},
        .layerCount = 1, .colorAttachmentCount = 1, .pColorAttachments = &color
    };

    const uint32_t texture_bytes = TEXTURE_SIZE * TEXTURE_SIZE * 4;
    VkBufferCreateInfo staging_create = {
        .sType = VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, .size = texture_bytes,
        .usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT | (preview ? VK_BUFFER_USAGE_TRANSFER_DST_BIT : 0)
    };
    VkBuffer staging;
    CHECK(vkCreateBuffer(device, &staging_create, NULL, &staging));
    VkMemoryRequirements requirements;
    vkGetBufferMemoryRequirements(device, staging, &requirements);
    VkPhysicalDeviceMemoryProperties memory;
    vkGetPhysicalDeviceMemoryProperties(adapter.handle, &memory);
    const VkMemoryPropertyFlags host = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    uint32_t type = 0;
    while (type < memory.memoryTypeCount && (!(requirements.memoryTypeBits & (1u << type)) ||
           (memory.memoryTypes[type].propertyFlags & host) != host)) ++type;
    if (type == memory.memoryTypeCount) check(VK_ERROR_OUT_OF_HOST_MEMORY, "Find texture staging memory");
    VkMemoryAllocateInfo allocation = {
        .sType = VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, .allocationSize = requirements.size, .memoryTypeIndex = type
    };
    VkDeviceMemory staging_memory;
    CHECK(vkAllocateMemory(device, &allocation, NULL, &staging_memory));
    CHECK(vkBindBufferMemory(device, staging, staging_memory, 0));
    void *mapped;
    CHECK(vkMapMemory(device, staging_memory, 0, texture_bytes, 0, &mapped));
    uint32_t random = 1;
    uint32_t *pixels = mapped;
    for (uint32_t i = 0; i < texture_bytes / 4; ++i)
    {
        random ^= random << 13;
        random ^= random >> 17;
        pixels[i] = random ^= random << 5;
    }
    vkUnmapMemory(device, staging_memory);

    CHECK(vkBeginCommandBuffer(command, &begin));
    transition(command, texture.handle, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL,
               VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT, 0, VK_ACCESS_TRANSFER_WRITE_BIT);
    VkBufferImageCopy copy = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                              .imageExtent = {TEXTURE_SIZE, TEXTURE_SIZE, 1}};
    vkCmdCopyBufferToImage(command, staging, texture.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 1, &copy);
    transition(command, texture.handle, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, VK_IMAGE_LAYOUT_SHADER_READ_ONLY_OPTIMAL,
               VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_FRAGMENT_SHADER_BIT,
               VK_ACCESS_TRANSFER_WRITE_BIT, VK_ACCESS_SHADER_READ_BIT);
    transition(command, target.handle, VK_IMAGE_LAYOUT_UNDEFINED, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
               VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
               0, VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT);
    CHECK(vkEndCommandBuffer(command));
    CHECK(vkQueueSubmit(queue, 1, &submit, fence));
    CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_C(5000000000)));
    if (preview)
        CHECK(vkMapMemory(device, staging_memory, 0, WIDTH * HEIGHT * 4, 0, &mapped));

    double start = clock_seconds();
    double phase_start = start + 5;
    double last_report = start;
    double last_preview = start - 1;
    int phase = -1;
    uint32_t frames = 0;
    uint32_t frame = 0;
    while (!parent_gone())
    {
        double now = clock_seconds();
        double measured = now - start - 5;
        int next = measured < 0 ? -1 : (int)(3 * measured / duration);
        if (next != phase || now - last_report >= 1)
        {
            printf("%.3f\t%d\t%.3f\n", now - start, phase,
                   phase < 0 ? 0 : frames / (now - phase_start));
            last_report = now;
        }
        if (next >= 3) break;
        if (next != phase)
        {
            phase = next;
            phase_start = now;
            frames = 0;
        }

        CHECK(vkResetFences(device, 1, &fence));
        CHECK(vkResetCommandPool(device, commands, 0));
        CHECK(vkBeginCommandBuffer(command, &begin));
        transition(command, target.handle, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                   VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                   VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT, VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT);
        vkCmdBeginRendering(command, &render);
        vkCmdBindPipeline(command, VK_PIPELINE_BIND_POINT_GRAPHICS, pipeline);
        vkCmdBindDescriptorSets(command, VK_PIPELINE_BIND_POINT_GRAPHICS, layout, 0, 1, &descriptor, 0, NULL);
        uint32_t constants[] = {phase < 0 ? 0u : (uint32_t)phase, frame++};
        vkCmdPushConstants(command, layout, push.stageFlags, 0, sizeof(constants), constants);
        vkCmdDraw(command, phase == 1 ? GEOMETRY_VERTICES : 3, 1, 0, 0);
        vkCmdEndRendering(command);
        int capture = preview && now - last_preview >= 0.25;
        if (capture)
        {
            transition(command, target.handle, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                       VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT, VK_PIPELINE_STAGE_TRANSFER_BIT,
                       VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT, VK_ACCESS_TRANSFER_READ_BIT);
            VkBufferImageCopy readback = {.imageSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1},
                                          .imageExtent = {WIDTH, HEIGHT, 1}};
            vkCmdCopyImageToBuffer(command, target.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, staging, 1, &readback);
            VkBufferMemoryBarrier host_read = {
                .sType = VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER, .srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT,
                .dstAccessMask = VK_ACCESS_HOST_READ_BIT, .srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                .dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED, .buffer = staging, .size = VK_WHOLE_SIZE
            };
            vkCmdPipelineBarrier(command, VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_HOST_BIT,
                                 0, 0, NULL, 1, &host_read, 0, NULL);
            transition(command, target.handle, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL, VK_IMAGE_LAYOUT_COLOR_ATTACHMENT_OPTIMAL,
                       VK_PIPELINE_STAGE_TRANSFER_BIT, VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT,
                       VK_ACCESS_TRANSFER_READ_BIT, VK_ACCESS_COLOR_ATTACHMENT_WRITE_BIT);
        }
        CHECK(vkEndCommandBuffer(command));
        CHECK(vkQueueSubmit(queue, 1, &submit, fence));
        CHECK(vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_C(2000000000)));
        ++frames;
        if (capture)
        {
            publish_preview(mapped);
            last_preview = now;
        }
    }

    if (preview) vkUnmapMemory(device, staging_memory);
    vkDestroyBuffer(device, staging, NULL);
    vkFreeMemory(device, staging_memory, NULL);
    vkDestroyFence(device, fence, NULL);
    vkDestroyCommandPool(device, commands, NULL);
    vkDestroyPipeline(device, pipeline, NULL);
    vkDestroyPipelineLayout(device, layout, NULL);
    vkDestroyDescriptorPool(device, descriptor_pool, NULL);
    vkDestroyDescriptorSetLayout(device, set_layout, NULL);
    vkDestroySampler(device, sampler, NULL);
    free_image(device, texture);
    free_image(device, target);
    vkDestroyDevice(device, NULL);
    return 0;
}

int main(int argc, char **argv)
{
    setvbuf(stdout, NULL, _IOLBF, 0);
    int list = argc == 2 && strcmp(argv[1], "--list") == 0;
    char *end = NULL;
    int preview = argc == 4 && strcmp(argv[3], "--preview") == 0;
    long duration = argc == 3 || preview ? strtol(argv[2], &end, 10) : 0;
    if (!list && (duration < 10 || duration > 600 || !end || *end)) return 2;
    VkApplicationInfo application = {
        .sType = VK_STRUCTURE_TYPE_APPLICATION_INFO, .pApplicationName = "LnxMon GPU Stress",
        .apiVersion = VK_API_VERSION_1_3
    };
    VkInstanceCreateInfo create = {.sType = VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO, .pApplicationInfo = &application};
    VkInstance instance;
    CHECK(vkCreateInstance(&create, NULL, &instance));
    uint32_t count = 0;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, NULL));
    VkPhysicalDevice *devices = calloc(count ? count : 1, sizeof(*devices));
    if (!devices) return 1;
    CHECK(vkEnumeratePhysicalDevices(instance, &count, devices));
    int result = list ? 0 : 2;
    for (uint32_t i = 0; i < count; ++i)
    {
        Adapter adapter;
        if (!read_adapter(devices[i], &adapter)) continue;
        if (list) printf("%s\t%s\t%s\n", adapter.key, adapter.pci, adapter.name);
        else if (!strcmp(adapter.key, argv[1]))
        {
            result = parent_gone() ? 0 : run(adapter, duration, preview);
            break;
        }
    }
    if (result == 2) fprintf(stderr, "The selected Vulkan adapter is unavailable.\n");
    free(devices);
    vkDestroyInstance(instance, NULL);
    return result;
}

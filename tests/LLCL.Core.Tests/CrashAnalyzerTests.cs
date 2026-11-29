using LLCL.Core.Minecraft;
using Xunit;

namespace LLCL.Core.Tests;

/// <summary>
/// 崩溃报告分类。
/// 曾经把 OpenGL / GLFW 当通用关键词，导致几乎所有崩溃都被判成「显卡驱动问题」，
/// 把用户引向完全错误的排查方向。
/// </summary>
public class CrashAnalyzerTests
{
    [Fact]
    public void 只出现OpenGL字样时不判为显卡问题()
    {
        // 这是最常见的误判场景：模组栈里提到 opengl / glfw，但崩溃原因不是显卡
        const string text = """
        java.lang.OutOfMemoryError: Java heap space
            at net.minecraft.client.renderer.OpenGLHelper.render(OpenGLHelper.java:100)
            at org.lwjgl.glfw.GLFW.glfwPollEvents(GLFW.java:3101)
        """;

        var report = CrashAnalyzer.ClassifyForTest(text);

        Assert.NotEqual("显卡驱动问题", report.Title);
    }

    [Fact]
    public void 明确的OpenGL上下文失败仍判为显卡问题()
    {
        const string text = """
        org.lwjgl.LWJGLException: Pixel format not accelerated
            at org.lwjgl.opengl.WindowsContextImplementation.nCreate(Unknown Source)
        """;

        var report = CrashAnalyzer.ClassifyForTest(text);

        Assert.Equal("显卡驱动问题", report.Title);
    }

    [Fact]
    public void 内存不足被判为内存问题()
    {
        const string text = "java.lang.OutOfMemoryError: Java heap space";

        var report = CrashAnalyzer.ClassifyForTest(text);

        Assert.Contains("内存", report.Title);
    }
}

// MonoGame - Copyright (C) MonoGame Foundation, Inc
// This file is subject to the terms and conditions defined in
// file 'LICENSE.txt', which is part of this source code package.

using System;
using System.Runtime.InteropServices;
using MonoGame.OpenGL;

namespace Microsoft.Xna.Framework.Graphics
{
    /// <summary>
    /// Reads a render target's colour back without stalling: <see cref="Begin"/> queues the copy
    /// into a pixel pack buffer on the GPU and returns at once; <see cref="End"/>, called a frame
    /// or two later, maps the buffer. <see cref="Texture2D.GetData{T}(T[])"/> instead waits for the
    /// GPU to finish everything queued before it. Desktop OpenGL only.
    /// </summary>
    public sealed class AsyncReadback : IDisposable
    {
        private readonly RenderTarget2D target;
        private readonly int bytes;
        private int pbo;
        private int fbo;
        private bool pending;

        /// <summary>Bytes in one readback: width * height * bytes per pixel of the target's format.</summary>
        public int ByteCount { get { return bytes; } }

        /// <summary>True between <see cref="Begin"/> and <see cref="End"/>.</summary>
        public bool Pending { get { return pending; } }

        public AsyncReadback(RenderTarget2D target)
        {
            this.target = target;
            bytes = target.Width * target.Height * target.Format.GetSize();
        }

        /// <summary>Queues the copy of the target's current contents into the pack buffer.</summary>
        public unsafe void Begin()
        {
            if (pbo == 0)
            {
                GL.GenBuffers(1, out pbo);
                GL.BindBuffer(BufferTarget.PixelPackBuffer, pbo);
                GL.BufferData(BufferTarget.PixelPackBuffer, (IntPtr)bytes, IntPtr.Zero, BufferUsageHint.StreamRead);
                GraphicsExtensions.CheckGLError();
            }
            else
            {
                GL.BindBuffer(BufferTarget.PixelPackBuffer, pbo);
            }
            if (fbo == 0)
                GL.GenFramebuffers(1, out fbo);

            int previous;
            GL.GetIntegerv(0x8CA6 /* GL_FRAMEBUFFER_BINDING */, &previous);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, target.glTexture, 0);
            GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
            // With a pack buffer bound the data pointer is an offset into it; the call doesn't wait.
            GL.ReadPixelsInternal(0, 0, target.Width, target.Height, target.glFormat, target.glType, IntPtr.Zero);
            GraphicsExtensions.CheckGLError();
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, previous);
            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            pending = true;
        }

        /// <summary>
        /// Copies the queued readback into <paramref name="data"/> (the target's pixel bytes, rows
        /// bottom to top as GL returns them). Returns false if nothing was queued or the map failed.
        /// </summary>
        public bool End(byte[] data)
        {
            if (!pending) return false;
            pending = false;
            GL.BindBuffer(BufferTarget.PixelPackBuffer, pbo);
            var ptr = GL.MapBuffer(BufferTarget.PixelPackBuffer, BufferAccess.ReadOnly);
            bool ok = ptr != IntPtr.Zero;
            if (ok)
            {
                Marshal.Copy(ptr, data, 0, Math.Min(bytes, data.Length));
                GL.UnmapBuffer(BufferTarget.PixelPackBuffer);
            }
            GL.BindBuffer(BufferTarget.PixelPackBuffer, 0);
            GraphicsExtensions.CheckGLError();
            return ok;
        }

        public void Dispose()
        {
            if (pbo != 0) { GL.DeleteBuffers(1, ref pbo); pbo = 0; }
            if (fbo != 0) { GL.DeleteFramebuffers(1, ref fbo); fbo = 0; }
            pending = false;
        }
    }
}

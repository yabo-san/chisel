// MonoGame - Copyright (C) MonoGame Foundation, Inc
// This file is subject to the terms and conditions defined in
// file 'LICENSE.txt', which is part of this source code package.

using System;
using MonoGame.OpenGL;

namespace Microsoft.Xna.Framework.Graphics
{
    public partial class RenderTarget2D
    {
        private static Action<RenderTarget2D> DisposeAction =
            (t) => t.GraphicsDevice.PlatformDeleteRenderTarget(t);

        int IRenderTarget.GLTexture
        {
            get { return glTexture; }
        }

        TextureTarget IRenderTarget.GLTarget
        {
            get { return glTarget; }
        }

        int IRenderTarget.GLColorBuffer { get; set; }
        int IRenderTarget.GLDepthBuffer { get; set; }
        int IRenderTarget.GLStencilBuffer { get; set; }
        int IRenderTarget.GLDepthTexture { get; set; }

        private DepthTextureView depthTextureView;

        public Texture2D DepthTexture
        {
            get
            {
                var depthGLTexture = ((IRenderTarget)this).GLDepthTexture;
                if (depthGLTexture == 0)
                    return null;

                if (depthTextureView == null || depthTextureView.glTexture != depthGLTexture)
                    depthTextureView = new DepthTextureView(GraphicsDevice, width, height, depthGLTexture);

                return depthTextureView;
            }
        }

        TextureTarget IRenderTarget.GetFramebufferTarget(RenderTargetBinding renderTargetBinding)
        {
            return glTarget;
        }

        private void PlatformConstruct(GraphicsDevice graphicsDevice, int width, int height, bool mipMap,
            DepthFormat preferredDepthFormat, int preferredMultiSampleCount, RenderTargetUsage usage, bool shared)
        {
            Threading.BlockOnUIThread(() =>
            {
                graphicsDevice.PlatformCreateRenderTarget(
                    this, width, height, mipMap, this.Format, preferredDepthFormat, preferredMultiSampleCount, usage);
            });
        }

        private void PlatformGraphicsDeviceResetting()
        {
        }

        /// <summary/>
        protected override void Dispose(bool disposing)
        {
            if (!IsDisposed)
            {
                depthTextureView?.Release();
                depthTextureView = null;
                if (GraphicsDevice != null)
                {
                    Threading.BlockOnUIThread(DisposeAction, this);
                }
            }

            base.Dispose(disposing);
        }

        private sealed class DepthTextureView : Texture2D
        {
            internal DepthTextureView(GraphicsDevice graphicsDevice, int width, int height, int depthGLTexture)
                : base(graphicsDevice, width, height, false, SurfaceFormat.Single, SurfaceType.SwapChainRenderTarget)
            {
                glTexture = depthGLTexture;
                glTarget = TextureTarget.Texture2D;
            }

            // Owned by the render target: never deletes the GL texture itself.
            protected override void Dispose(bool disposing)
            {
            }

            /// <summary>Chisel: the owning target is going away; drop the shared GL name.</summary>
            internal void Release()
            {
                if (GraphicsDevice != null)
                {
                    GraphicsDevice.Textures?.Forget(this);
                    GraphicsDevice.VertexTextures?.Forget(this);
                }
                glTexture = -1;
            }
        }
    }
}

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

namespace HENGINE.Engine.App.Ui.Bridge
{
    [StructLayout(LayoutKind.Sequential)]
    public struct HzVec3 { public float X, Y, Z; }
    
    [StructLayout(LayoutKind.Sequential)]
    public struct HzVec4 { public float X, Y, Z, W; }
    
    [StructLayout(LayoutKind.Sequential)]
    public struct HzMat4 { 
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public float[] M; 
    }
    
    [StructLayout(LayoutKind.Sequential)]
    public struct HzBounds { public HzVec3 Min; public HzVec3 Max; }

    public class MathNativeMethods
    {
        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern void BridgeMath_Mat4ToArray(IntPtr mat4_ptr, IntPtr out_array_16);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeMath_ConvexHull(IntPtr points, int count, IntPtr out_verts);

        [DllImport("HENGINEBridge.dll", CallingConvention = CallingConvention.Cdecl)]
        public static extern int BridgeMath_DracoCompress(IntPtr verts, int vCount, IntPtr out_buf);
    }

    public class TransformViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        
        private HzVec3 _position;
        public HzVec3 Position { 
            get => _position; 
            set { 
                _position = value; 
                OnPropertyChanged(nameof(Position)); 
                OnPropertyChanged(nameof(PosX));
                OnPropertyChanged(nameof(PosY));
                OnPropertyChanged(nameof(PosZ));
            } 
        }
        
        public float PosX {
            get => _position.X;
            set {
                if (_position.X != value) {
                    _position.X = value;
                    OnPropertyChanged(nameof(PosX));
                    OnPropertyChanged(nameof(Position));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        
        public float PosY {
            get => _position.Y;
            set {
                if (_position.Y != value) {
                    _position.Y = value;
                    OnPropertyChanged(nameof(PosY));
                    OnPropertyChanged(nameof(Position));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        
        public float PosZ {
            get => _position.Z;
            set {
                if (_position.Z != value) {
                    _position.Z = value;
                    OnPropertyChanged(nameof(PosZ));
                    OnPropertyChanged(nameof(Position));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private HzVec3 _rotation;
        public HzVec3 Rotation { 
            get => _rotation; 
            set { 
                _rotation = value; 
                OnPropertyChanged(nameof(Rotation)); 
                OnPropertyChanged(nameof(RotX));
                OnPropertyChanged(nameof(RotY));
                OnPropertyChanged(nameof(RotZ));
            } 
        }

        public float RotX {
            get => _rotation.X;
            set {
                if (_rotation.X != value) {
                    _rotation.X = value;
                    OnPropertyChanged(nameof(RotX));
                    OnPropertyChanged(nameof(Rotation));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float RotY {
            get => _rotation.Y;
            set {
                if (_rotation.Y != value) {
                    _rotation.Y = value;
                    OnPropertyChanged(nameof(RotY));
                    OnPropertyChanged(nameof(Rotation));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float RotZ {
            get => _rotation.Z;
            set {
                if (_rotation.Z != value) {
                    _rotation.Z = value;
                    OnPropertyChanged(nameof(RotZ));
                    OnPropertyChanged(nameof(Rotation));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }
        
        private HzVec3 _scale;
        public HzVec3 Scale { 
            get => _scale; 
            set { 
                _scale = value; 
                OnPropertyChanged(nameof(Scale)); 
                OnPropertyChanged(nameof(ScaleX));
                OnPropertyChanged(nameof(ScaleY));
                OnPropertyChanged(nameof(ScaleZ));
            } 
        }

        public float ScaleX {
            get => _scale.X;
            set {
                if (_scale.X != value) {
                    _scale.X = value;
                    OnPropertyChanged(nameof(ScaleX));
                    OnPropertyChanged(nameof(Scale));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float ScaleY {
            get => _scale.Y;
            set {
                if (_scale.Y != value) {
                    _scale.Y = value;
                    OnPropertyChanged(nameof(ScaleY));
                    OnPropertyChanged(nameof(Scale));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public float ScaleZ {
            get => _scale.Z;
            set {
                if (_scale.Z != value) {
                    _scale.Z = value;
                    OnPropertyChanged(nameof(ScaleZ));
                    OnPropertyChanged(nameof(Scale));
                    TransformChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public event EventHandler? TransformChanged;

        private void OnPropertyChanged(string name) {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }

    public class MeshInfoViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        private int _vertexCount;
        public int VertexCount
        {
            get => _vertexCount;
            set { if (_vertexCount != value) { _vertexCount = value; OnPropertyChanged(nameof(VertexCount)); } }
        }

        private int _faceCount;
        public int FaceCount
        {
            get => _faceCount;
            set { if (_faceCount != value) { _faceCount = value; OnPropertyChanged(nameof(FaceCount)); } }
        }

        private int _subdivisionLevel;
        public int SubdivisionLevel
        {
            get => _subdivisionLevel;
            set { if (_subdivisionLevel != value) { _subdivisionLevel = value; OnPropertyChanged(nameof(SubdivisionLevel)); } }
        }

        private void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class BoundsViewModel : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public HzBounds Bounds { get; set; }
    }
}

using UnityEngine;

/// <summary>
/// 相机控制器
/// WASD 控制移动，鼠标控制视角方向，按住 Shift 加速移动
/// 按住鼠标右键时才旋转视角，松开后鼠标恢复自由
/// </summary>
public class CameraController : MonoBehaviour
{
    [Header("移动参数")]
    [Tooltip("基础移动速度（单位/秒）")]
    public float moveSpeed = 20f;

    [Tooltip("按住 Shift 时的加速倍率")]
    public float shiftMultiplier = 3f;

    [Header("视角参数")]
    [Tooltip("鼠标灵敏度")]
    public float mouseSensitivity = 3f;

    [Tooltip("垂直视角最大仰角")]
    public float maxPitch = 89f;

    [Tooltip("垂直视角最大俯角")]
    public float minPitch = -89f;

    // 当前欧拉角
    private float _yaw;
    private float _pitch;

    private void Start()
    {
        // 用当前相机的旋转初始化欧拉角
        Vector3 euler = transform.eulerAngles;
        _yaw = euler.y;
        _pitch = euler.x;

        // 将 pitch 从 [0, 360) 映射到 [-180, 180)
        if (_pitch > 180f)
            _pitch -= 360f;
    }

    private void Update()
    {
        HandleRotation();
        HandleMovement();
    }

    /// <summary>
    /// 按住鼠标右键时，鼠标移动控制视角旋转
    /// </summary>
    private void HandleRotation()
    {
        if (!Input.GetMouseButton(1)) // 右键未按下时不旋转
            return;

        float mouseX = Input.GetAxis("Mouse X") * mouseSensitivity;
        float mouseY = Input.GetAxis("Mouse Y") * mouseSensitivity;

        _yaw += mouseX;
        _pitch -= mouseY;

        // 限制俯仰角度
        _pitch = Mathf.Clamp(_pitch, minPitch, maxPitch);

        transform.eulerAngles = new Vector3(_pitch, _yaw, 0f);
    }

    /// <summary>
    /// WASD 控制移动，基于相机当前朝向
    /// W/S 沿相机前方移动，A/D 沿相机右方移动
    /// </summary>
    private void HandleMovement()
    {
        float speed = moveSpeed;

        // 按住 Shift 加速
        if (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift))
        {
            speed *= shiftMultiplier;
        }

        Vector3 move = Vector3.zero;

        // 获取相机的前方和右方向量（忽略 Y 分量，保持水平移动）
        Vector3 forward = transform.forward;
        Vector3 right = transform.right;
        forward.y = 0f;
        right.y = 0f;
        forward.Normalize();
        right.Normalize();

        // W - 前进
        if (Input.GetKey(KeyCode.W))
            move += forward;

        // S - 后退
        if (Input.GetKey(KeyCode.S))
            move -= forward;

        // A - 左移
        if (Input.GetKey(KeyCode.A))
            move -= right;

        // D - 右移
        if (Input.GetKey(KeyCode.D))
            move += right;

        // 归一化防止斜向移动速度过快
        if (move.sqrMagnitude > 1f)
            move.Normalize();

        transform.position += move * speed * Time.deltaTime;
    }
}
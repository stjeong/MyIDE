# MyIDE 작업 규칙

기능 추가 후 빌드가 성공하면 해당 빌드의 출력 디렉터리 내용을 `robocopy "<빌드 출력 디렉터리>" "E:\utils\MyIDE\bin" /E`로 복사한다. Robocopy 종료 코드가 8 이상이면 복사 실패로 보고한다.
